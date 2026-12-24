var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "aegis-gateway" }));

app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/mcp"))
    {
        var protocolVersion = context.Request.Headers["MCP-Protocol-Version"].ToString();
        var method = context.Request.Headers["Mcp-Method"].ToString();
        var toolName = context.Request.Headers["Mcp-Name"].ToString();

        app.Logger.LogInformation(
            "MCP Request -> Version={Version} Method={Method} Name={ToolName}",
            string.IsNullOrEmpty(protocolVersion) ? "unspecified" : protocolVersion,
            string.IsNullOrEmpty(method) ? "unspecified" : method,
            string.IsNullOrEmpty(toolName) ? "n/a" : toolName);
    }

    await next();
});

app.MapReverseProxy();

app.Run();