using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "mock-upstreams" }));

app.MapPost("/v1/chat/completions", async (HttpContext ctx, CancellationToken ct) =>
{
    using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
    var root = doc.RootElement;
    var model = root.TryGetProperty("model", out var m) ? m.GetString() ?? "mock-gpt" : "mock-gpt";
    var stream = root.TryGetProperty("stream", out var s) && s.GetBoolean();
    var delayMs = root.TryGetProperty("mock_delay_ms", out var d) ? d.GetInt32() : 25;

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
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = "Mock LLM response from Aegis.MockUpstreams." },
                    finish_reason = "stop"
                }
            },
            usage = new { prompt_tokens = 24, completion_tokens = 12, total_tokens = 36 }
        });
    }

    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";

    var tokens = new[] { "AegisMCP ", "streaming ", "mock ", "tokens ", "OK." };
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
        usage = new { prompt_tokens = 24, completion_tokens = tokens.Length, total_tokens = 24 + tokens.Length }
    });
    await ctx.Response.WriteAsync($"data: {usageChunk}\n\n", ct);
    await ctx.Response.WriteAsync("data: [DONE]\n\n", ct);
    await ctx.Response.Body.FlushAsync(ct);
    return Results.Empty;
});

app.Run();