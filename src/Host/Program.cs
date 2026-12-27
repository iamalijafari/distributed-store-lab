using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Dapper;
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
    using (var db = store.Open())
    {
        Seed("10000000-0000-0000-0000-000000000001", "admin", "Admin");
        Seed("10000000-0000-0000-0000-000000000002", "customer", "Customer");
        Seed("10000000-0000-0000-0000-000000000003", "guest", "Customer");
        void Seed(string id, string name, string accountRole) =>
            db.Execute("INSERT INTO accounts VALUES(@id,@name,@accountRole,@hash) ON CONFLICT DO NOTHING",
                new { id = Guid.Parse(id), name, accountRole, hash = hasher.HashPassword(name, name + "-demo") });
    }
    app.MapPost("/login", (Login input) =>
    {
        if (string.IsNullOrEmpty(input.Name) || string.IsNullOrEmpty(input.Password) || input.Password.Length > 128)
            return Results.Unauthorized();
        using var db = store.Open();
        var account = db.QuerySingleOrDefault<Account>("SELECT id,name,role,hash FROM accounts WHERE name=@Name", input);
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
    app.MapGet("/products", () =>
    {
        using var db = store.Open();
        return db.Query<Product>("SELECT id,name,cents,stock FROM products ORDER BY id").AsList();
    });
    app.MapPut("/products/{id}", (string id, ProductEdit edit) =>
    {
        if (id.Length is < 1 or > 40 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
            string.IsNullOrWhiteSpace(edit.Name) || edit.Name.Length > 80 || edit.Cents is < 1 or > 100000 ||
            edit.AddStock is < 0 or > 1000) return Results.BadRequest();
        using var db = store.Open();
        db.Execute("""
            INSERT INTO products VALUES(@id,@Name,@Cents,@AddStock) ON CONFLICT(id) DO UPDATE
                SET name=excluded.name,cents=excluded.cents,stock=products.stock+excluded.stock
            """, new { id, edit.Name, edit.Cents, edit.AddStock });
        return Results.NoContent();
    }).RequireAuthorization("admin");
}
if (role == "wallet")
    app.MapGet("/wallet", (ClaimsPrincipal user) =>
    {
        using var db = store.Open();
        var outcomes = db.Query<string>("SELECT outcome FROM charges WHERE owner=@owner", new { owner = Owner(user) }).AsList();
        return new { approved = outcomes.Count(x => x == "PaymentSucceeded"), declined = outcomes.Count(x => x == "PaymentDeclined") };
    }).RequireAuthorization("customer");
if (role == "notifications")
    app.MapGet("/notices/{id:guid}", (Guid id, ClaimsPrincipal user) =>
    {
        using var db = store.Open();
        var state = db.QuerySingleOrDefault<string>("SELECT state FROM notices WHERE id=@id AND owner=@owner",
            new { id, owner = Owner(user) });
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
        if (!Guid.TryParse((string?)request.Headers["Idempotency-Key"], out var token) || token == Guid.Empty ||
            string.IsNullOrWhiteSpace(input.Product) || input.Product.Length > 40 ||
            input.Quantity is < 1 or > 99 || input.Payment is not ("approve" or "decline" or "ambiguous"))
            return Results.BadRequest(new { code = "invalid_checkout" });
        using var db = store.Open();
        using var tx = db.BeginTransaction();
        var id = Guid.NewGuid();
        var owner = Owner(user);
        var written = db.Execute("""
            INSERT INTO orders(id,owner,token,product,quantity,payment,state)
            VALUES(@id,@owner,@token,@Product,@Quantity,@Payment,'Reserving') ON CONFLICT(owner,token) DO NOTHING
            """, new { id, owner, token, input.Product, input.Quantity, input.Payment }, tx);
        var order = db.QuerySingle<Order>($"SELECT {Store.OrderFields} FROM orders WHERE owner=@owner AND token=@token",
            new { owner, token }, tx);
        if (order.Product != input.Product || order.Quantity != input.Quantity || order.Payment != input.Payment)
            return Results.Conflict(new { code = "idempotency_conflict" });
        if (written == 1)
            Store.Send(tx, "inventory", new(Guid.NewGuid(), id, "Reserve", owner, input.Product, input.Quantity, input.Payment));
        tx.Commit();
        return Results.Accepted($"/orders/{order.Id}", order);
    }).RequireAuthorization("customer");
    app.MapGet("/orders/{id:guid}", (Guid id, ClaimsPrincipal user) =>
    {
        using var db = store.Open();
        var order = db.QuerySingleOrDefault<Order>($"SELECT {Store.OrderFields} FROM orders WHERE id=@id AND owner=@owner",
            new { id, owner = Owner(user) });
        return order is null ? Results.NotFound() : Results.Ok(order);
    }).RequireAuthorization("customer");
}
app.Run();

static Guid Owner(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue("sub")!);

record Login(string Name, string Password);
record Account(Guid Id, string Name, string Role, string Hash);
record CheckoutRequest(string Product, int Quantity, string Payment);
record ProductEdit(string Name, int Cents, int AddStock);
