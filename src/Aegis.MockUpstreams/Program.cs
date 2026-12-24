using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

var aspireUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenAnyIP(5101); // Primary Mock LLM (fronted by Toxiproxy on 8666)
    k.ListenAnyIP(5102); // Backup Mock LLM (fallback destination)

    if (!string.IsNullOrWhiteSpace(aspireUrls))
    {
        foreach (var raw in aspireUrls.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Port is not (5101 or 5102))
            {
                k.ListenLocalhost(uri.Port);
            }
        }
    }
});

var app = builder.Build();

static string GetProviderName(HttpContext ctx) =>
    ctx.Connection.LocalPort == 5102 ? "llm-backup" : "llm-primary";

app.MapGet("/health", (HttpContext ctx) =>
    Results.Ok(new { status = "healthy", provider = GetProviderName(ctx), port = ctx.Connection.LocalPort }));

app.MapPost("/v1/chat/completions", async (HttpContext ctx, CancellationToken ct) =>
{
    var provider = GetProviderName(ctx);
    ctx.Response.Headers["X-Mock-Provider"] = provider;

    using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
    var root = doc.RootElement;
    var model = root.TryGetProperty("model", out var m) ? m.GetString() ?? "mock-gpt" : "mock-gpt";
    var stream = root.TryGetProperty("stream", out var s) && s.GetBoolean();
    var delayMs = root.TryGetProperty("mock_delay_ms", out var d) ? d.GetInt32() : 25;
    var completionTokens = root.TryGetProperty("mock_completion_tokens", out var c) ? c.GetInt32() : 12;

    if (delayMs > 0)
    {
        await Task.Delay(delayMs, ct);
    }

    if (!stream)
    {
        return Results.Ok(new
        {
            id = $"chatcmpl-{Guid.NewGuid():N}",
            @object = "chat.completion",
            model,
            provider,
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = $"Response from {provider} ({model})." },
                    finish_reason = "stop"
                }
            },
            usage = new
            {
                prompt_tokens = 24,
                completion_tokens = completionTokens,
                total_tokens = 24 + completionTokens
            }
        });
    }

    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";

    var tokens = new[] { $"[{provider}] ", "AegisMCP ", "streaming ", "tokens ", "OK." };
    foreach (var token in tokens)
    {
        var chunk = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-stream",
            @object = "chat.completion.chunk",
            model,
            choices = new[] { new { index = 0, delta = new { content = token }, finish_reason = (string?)null } }
        });
        await ctx.Response.WriteAsync($"data: {chunk}\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
        await Task.Delay(15, ct);
    }

    var usageChunk = JsonSerializer.Serialize(new
    {
        id = "chatcmpl-stream",
        @object = "chat.completion.chunk",
        model,
        choices = Array.Empty<object>(),
        usage = new
        {
            prompt_tokens = 24,
            completion_tokens = completionTokens,
            total_tokens = 24 + completionTokens
        }
    });
    await ctx.Response.WriteAsync($"data: {usageChunk}\n\n", ct);
    await ctx.Response.WriteAsync("data: [DONE]\n\n", ct);
    await ctx.Response.Body.FlushAsync(ct);
    return Results.Empty;
});

app.Run();