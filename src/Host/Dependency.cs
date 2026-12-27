namespace StoreLab;

sealed class Dependency(string origin)
{
    readonly HttpClient client = new() { BaseAddress = new(origin), Timeout = TimeSpan.FromSeconds(1) };
    readonly SemaphoreSlim slots = new(4);
    long retryAt;

    public async Task<IResult> Send(string path, HttpContext context, object? body = null, HttpMethod? method = null)
    {
        if (Environment.TickCount64 < Interlocked.Read(ref retryAt) || !slots.Wait(0))
            return Unavailable();
        try
        {
            using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (context.Request.Headers.TryGetValue("Authorization", out var authorization))
                request.Headers.TryAddWithoutValidation("Authorization", (string?)authorization);
            using var response = await client.SendAsync(request, context.RequestAborted);
            if ((int)response.StatusCode >= 500)
            {
                Interlocked.Exchange(ref retryAt, Environment.TickCount64 + 3000);
                return Unavailable();
            }
            return Results.Content(await response.Content.ReadAsStringAsync(context.RequestAborted),
                response.Content.Headers.ContentType?.ToString(), statusCode: (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            Interlocked.Exchange(ref retryAt, Environment.TickCount64 + 3000);
            return Unavailable();
        }
        finally { slots.Release(); }
    }

    static IResult Unavailable() => Results.Json(new { code = "dependency_unavailable" }, statusCode: 503);
}
