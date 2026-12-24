using Aegis.Gateway.Mcp;
using Aegis.Gateway.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

var authority = builder.Configuration["AegisAuth:Authority"] ?? "http://127.0.0.1:8080/realms/aegis";
var resourceId = builder.Configuration["AegisAuth:ResourceIdentifier"] ?? "http://127.0.0.1:5000/mcp";
var prmUrl = "http://127.0.0.1:5000/.well-known/oauth-protected-resource/mcp";

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = authority;
        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
        options.MapInboundClaims = false; // Keep raw JWT claims: sub, azp, scope, aud, iss
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = authority,
            ValidateAudience = true,
            ValidAudience = resourceId,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(15)
        };
        options.Events = new JwtBearerEvents
        {
            OnChallenge = context =>
            {
                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{prmUrl}\"";
                return context.Response.WriteAsJsonAsync(new
                {
                    error = "unauthorized",
                    message = $"Valid OAuth 2.1 Bearer token with aud='{resourceId}' and iss='{authority}' is required."
                });
            }
        };
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("McpOAuthPolicy", policy => policy.RequireAuthenticatedUser());

builder.Services
    .AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "aegis-gateway" }));

// OAuth 2.1 Protected Resource Metadata (RFC 9728 / MCP 2026-07-28)
app.MapGet("/.well-known/oauth-protected-resource/mcp", () => Results.Ok(new
{
    resource = resourceId,
    authorization_servers = new[] { authority },
    scopes_supported = new[] { "mcp:read", "mcp:write" },
    bearer_methods_supported = new[] { "header" }
}));

app.UseAuthentication();
app.UseAuthorization();

app.MapReverseProxy(proxyPipeline =>
{
    proxyPipeline.UseMiddleware<VirtualKeyMiddleware>();
    proxyPipeline.UseMiddleware<McpProtocolMiddleware>();
});

app.Run();