using System.Net;
using Aegis.Gateway.Data;
using Aegis.Gateway.Llm;
using Aegis.Gateway.Mcp;
using Aegis.Gateway.Observability;
using Aegis.Gateway.Resilience;
using Aegis.Gateway.Security;
using Aegis.Gateway.Workflows;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.IdentityModel.Tokens;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Polly;
using Polly.Timeout;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;

var builder = WebApplication.CreateBuilder(args);

var authority = builder.Configuration["AegisAuth:Authority"] ?? "http://127.0.0.1:8080/realms/aegis";
var resourceId = builder.Configuration["AegisAuth:ResourceIdentifier"] ?? "http://127.0.0.1:5000/mcp";
var prmUrl = "http://127.0.0.1:5000/.well-known/oauth-protected-resource/mcp";
var primaryUrl = builder.Configuration["LlmUpstreams:PrimaryBaseUrl"] ?? "http://127.0.0.1:8666";
var backupUrl = builder.Configuration["LlmUpstreams:BackupBaseUrl"] ?? "http://127.0.0.1:5102";
var mcpToolsUrl = builder.Configuration["McpUpstreams:ToolsBaseUrl"] ?? "http://127.0.0.1:8001";
var pgConn = builder.Configuration.GetConnectionString("aegisdb")
    ?? "Host=127.0.0.1;Port=5432;Database=aegisdb;Username=postgres;Password=postgres";

var initialConcurrency = builder.Configuration.GetValue("AegisResilience:InitialConcurrencyLimit", 150);
var minConcurrency = builder.Configuration.GetValue("AegisResilience:MinConcurrencyLimit", 30);
var maxConcurrency = builder.Configuration.GetValue("AegisResilience:MaxConcurrencyLimit", 400);

// OpenTelemetry Traces + Metrics (exports automatically to Aspire Dashboard or OTel Collector via OTLP)
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(
        serviceName: "aegis-gateway",
        serviceVersion: AegisTelemetry.Version))
    .WithTracing(tracing => tracing
        .AddSource(AegisTelemetry.SourceName)
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddMeter(AegisTelemetry.SourceName)
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddOtlpExporter());

builder.AddRedisClient("redis");
builder.AddNatsClient("nats");
builder.AddNatsJetStream();

builder.Services.AddDbContextWithWolverineIntegration<AegisDbContext>(options =>
    options.UseNpgsql(pgConn));

builder.Host.UseWolverine(opts =>
{
    opts.UseRuntimeCompilation();
    opts.PersistMessagesWithPostgresql(pgConn, "wolverine");
    opts.UseEntityFrameworkCoreTransactions();
    opts.Policies.UseDurableLocalQueues();
    opts.Policies.AutoApplyTransactions();
});

builder.Services.AddSingleton<GatewayMetricsStore>();
builder.Services.AddSingleton<RedisTpmLimiter>();
builder.Services.AddSingleton(new VegasConcurrencyRegistry(initialConcurrency, minConcurrency, maxConcurrency));

builder.Services
    .AddHttpClient("llm-primary", client =>
    {
        client.BaseAddress = new Uri(primaryUrl);
        client.Timeout = Timeout.InfiniteTimeSpan;
    })
    .AddResilienceHandler("llm-primary-pipeline", (pipelineBuilder, context) =>
    {
        var metrics = context.ServiceProvider.GetRequiredService<GatewayMetricsStore>();
        var logger = context.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Aegis.CircuitBreaker");
        metrics.SetCircuitState("llm-primary", 0);

        var transientPredicate = new PredicateBuilder<HttpResponseMessage>()
            .Handle<HttpRequestException>()
            .Handle<TimeoutRejectedException>()
            .HandleResult(r => r.StatusCode == HttpStatusCode.TooManyRequests || (int)r.StatusCode >= 500);

        pipelineBuilder
            .AddTimeout(TimeSpan.FromSeconds(10))
            .AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 1,
                BackoffType = DelayBackoffType.Exponential,
                Delay = TimeSpan.FromMilliseconds(100),
                UseJitter = true,
                ShouldHandle = transientPredicate
            })
            .AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
            {
                FailureRatio = 0.15,
                MinimumThroughput = 5,
                SamplingDuration = TimeSpan.FromSeconds(10),
                BreakDuration = TimeSpan.FromSeconds(20),
                ShouldHandle = transientPredicate,
                OnOpened = args =>
                {
                    metrics.SetCircuitState("llm-primary", 1);
                    logger.LogWarning("Circuit OPENED for llm-primary for {Duration}s", args.BreakDuration.TotalSeconds);
                    return ValueTask.CompletedTask;
                },
                OnHalfOpened = _ =>
                {
                    metrics.SetCircuitState("llm-primary", 2);
                    logger.LogInformation("Circuit HALF-OPEN for llm-primary (probing)");
                    return ValueTask.CompletedTask;
                },
                OnClosed = _ =>
                {
                    metrics.SetCircuitState("llm-primary", 0);
                    logger.LogInformation("Circuit CLOSED for llm-primary (recovered)");
                    return ValueTask.CompletedTask;
                }
            })
            .AddTimeout(TimeSpan.FromSeconds(2));
    });

builder.Services.AddHttpClient("llm-backup", client =>
{
    client.BaseAddress = new Uri(backupUrl);
    client.Timeout = TimeSpan.FromSeconds(15);
});

builder.Services.AddHttpClient("mcp-tools-direct", client =>
{
    client.BaseAddress = new Uri(mcpToolsUrl);
    client.Timeout = TimeSpan.FromSeconds(15);
});

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = authority;
        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
        options.MapInboundClaims = false;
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

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AegisDbContext>();
    await AegisDbContext.InitializeSchemaAsync(db);

    var js = scope.ServiceProvider.GetRequiredService<INatsJSContext>();
    try
    {
        await js.GetStreamAsync("AEGIS_AUDIT");
    }
    catch (NatsJSApiException)
    {
        await js.CreateStreamAsync(new StreamConfig(name: "AEGIS_AUDIT", subjects: ["aegis.audit.>"]));
    }
}

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "aegis-gateway" }));

app.MapGet("/metrics/summary", (GatewayMetricsStore metrics, VegasConcurrencyRegistry registry) =>
    Results.Ok(metrics.GetSnapshot(registry.GetAllStats())));

app.MapGet("/.well-known/oauth-protected-resource/mcp", () => Results.Ok(new
{
    resource = resourceId,
    authorization_servers = new[] { authority },
    scopes_supported = new[] { "mcp:read", "mcp:write" },
    bearer_methods_supported = new[] { "header" }
}));

app.MapApprovalAndReceiptEndpoints();

app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<VirtualKeyMiddleware>();
app.UseMiddleware<AdaptiveConcurrencyMiddleware>();

app.MapPost("/v1/chat/completions", LlmRouterEndpoint.HandleChatCompletionsAsync);

app.MapReverseProxy(proxyPipeline =>
{
    proxyPipeline.UseMiddleware<McpProtocolMiddleware>();
});

app.Run();