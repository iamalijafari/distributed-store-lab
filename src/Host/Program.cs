using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using StoreLab.Application;
using StoreLab.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using StoreLab;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
var role = config["STORE_ROLE"] ?? "orders";
var store = new Store(role, config["STORE_DB"] ?? throw new InvalidOperationException("STORE_DB is required"));
var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["STORE_KEY"] ?? throw new InvalidOperationException("STORE_KEY is required")));
store.Initialize();
IServiceData data = store;
var checkout = new CheckoutHandler(store);
var catalog = new CatalogHandler(data);
if (role != "identity")
    builder.Services.AddHostedService(services => new Broker(store,
        config["STORE_BROKER"] ?? "amqp://guest:guest@localhost",
        config.GetValue<bool>("STORE_TEST_REDELIVERY"), services.GetRequiredService<ILogger<Broker>>()));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.MapInboundClaims = false;
    options.TokenValidationParameters = new()
    {
        ValidIssuer = "store-lab", ValidAudience = "store-lab-api", IssuerSigningKey = key,
        ValidateIssuerSigningKey = true, ValidateLifetime = true, ClockSkew = TimeSpan.Zero, RoleClaimType = "role"
    };
});
builder.Services.AddAuthorizationBuilder().AddPolicy("customer", p => p.RequireRole("Customer"))
    .AddPolicy("admin", p => p.RequireRole("Admin"));
var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health", () => Results.Ok(new { role }));

if (role == "identity")
{
    var hasher = new PasswordHasher<string>();
    Seed("10000000-0000-0000-0000-000000000001", "admin", "Admin");
    Seed("10000000-0000-0000-0000-000000000002", "customer", "Customer");
    Seed("10000000-0000-0000-0000-000000000003", "guest", "Customer");
    void Seed(string id, string name, string accountRole) =>
        data.SeedAccount(new(Guid.Parse(id), name, accountRole, hasher.HashPassword(name, name + "-demo")));
    app.MapPost("/login", (Login input) =>
    {
        if (string.IsNullOrEmpty(input.Name) || string.IsNullOrEmpty(input.Password) || input.Password.Length > 128)
            return Results.Unauthorized();
        var account = data.FindAccount(input.Name);
        if (account is null || hasher.VerifyHashedPassword(account.Name, account.Hash, input.Password) == PasswordVerificationResult.Failed)
            return Results.Unauthorized();
        var jwt = new JwtSecurityToken("store-lab", "store-lab-api", [
            new Claim("sub", account.Id.ToString()), new Claim("role", account.Role)
        ], expires: DateTime.UtcNow.AddMinutes(15), signingCredentials: new(key, SecurityAlgorithms.HmacSha256));
        return Results.Ok(new { token = new JwtSecurityTokenHandler().WriteToken(jwt), role = account.Role, subject = account.Id });
    });
}
if (role == "inventory")
{
    app.MapGet("/products", catalog.List);
    app.MapPut("/products/{id}", (string id, ProductEdit edit) =>
        catalog.Save(id, edit) ? Results.NoContent() : Results.BadRequest()).RequireAuthorization("admin");
}
if (role == "wallet")
    app.MapGet("/wallet", (ClaimsPrincipal user) => data.WalletSummary(Owner(user))).RequireAuthorization("customer");
if (role == "notifications")
    app.MapGet("/notices/{id:guid}", (Guid id, ClaimsPrincipal user) =>
    {
        var state = data.Notice(Owner(user), id);
        return state is null ? Results.NotFound() : Results.Ok(new { state });
    }).RequireAuthorization("customer");

if (role == "orders")
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
    Dependency Upstream(string name) => new(config["STORE_" + name.ToUpperInvariant()] ?? $"http://{name}:8080");
    var inventory = Upstream("inventory");
    var identity = Upstream("identity");
    var wallet = Upstream("wallet");
    var notices = Upstream("notifications");
    app.MapGet("/products", (HttpContext context, CancellationToken _) => inventory.Send("/products", context));
    app.MapPost("/login", (HttpContext context, Login input) => identity.Send("/login", context, input, HttpMethod.Post));
    app.MapPut("/products/{id}", (HttpContext context, string id, ProductEdit input) =>
        inventory.Send($"/products/{Uri.EscapeDataString(id)}", context, input, HttpMethod.Put)).RequireAuthorization("admin");
    app.MapGet("/wallet", (HttpContext context, CancellationToken _) => wallet.Send("/wallet", context)).RequireAuthorization("customer");
    app.MapGet("/orders/{id:guid}/notice", (HttpContext context, Guid id) =>
        notices.Send($"/notices/{id}", context)).RequireAuthorization("customer");

    app.MapPost("/orders", (HttpRequest request, ClaimsPrincipal user, CheckoutRequest input) =>
    {
        var result = checkout.Submit(Owner(user), request.Headers["Idempotency-Key"], input);
        return result.Error switch
        {
            "invalid_checkout" => Results.BadRequest(new { code = result.Error }),
            "idempotency_conflict" => Results.Conflict(new { code = result.Error }),
            _ => Results.Accepted($"/orders/{result.Order!.Id}", result.Order)
        };
    }).RequireAuthorization("customer");
    app.MapGet("/orders/{id:guid}", (Guid id, ClaimsPrincipal user) =>
    {
        var order = checkout.Get(Owner(user), id);
        return order is null ? Results.NotFound() : Results.Ok(order);
    }).RequireAuthorization("customer");
}
app.Run();

static Guid Owner(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue("sub")!);

record Login(string Name, string Password);
