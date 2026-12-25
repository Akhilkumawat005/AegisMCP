using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres")
    .WithDataVolume()
    .AddDatabase("aegisdb");

var redis = builder.AddRedis("redis");

var nats = builder.AddNats("nats")
    .WithJetStream();

var keycloakRealmDir = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "..", "infra", "keycloak"));
var toxiproxyConfigDir = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "..", "infra", "toxiproxy"));

var keycloak = builder.AddContainer("keycloak", "quay.io/keycloak/keycloak", "26.8.3")
    .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "admin")
    .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", "admin")
    .WithEnvironment("KC_HTTP_ENABLED", "true")
    .WithEnvironment("KC_HOSTNAME", "http://127.0.0.1:8080")
    .WithBindMount(keycloakRealmDir, "/opt/keycloak/data/import", isReadOnly: true)
    .WithArgs("start-dev", "--import-realm", "--features=cimd,resource-indicators")
    .WithHttpEndpoint(port: 8080, targetPort: 8080, name: "http")
    .WithHttpHealthCheck("/realms/aegis/.well-known/openid-configuration");

var toxiproxy = builder.AddContainer("toxiproxy", "ghcr.io/shopify/toxiproxy", "2.12.0")
    .WithBindMount(toxiproxyConfigDir, "/config", isReadOnly: true)
    .WithArgs("-host=0.0.0.0", "-config=/config/proxies.json")
    .WithHttpEndpoint(port: 8474, targetPort: 8474, name: "control")
    .WithEndpoint(port: 8666, targetPort: 8666, name: "llm-proxy");

var mockUpstreams = builder.AddDotnetProject(
    "mock-upstreams",
    "../Aegis.MockUpstreams/Aegis.MockUpstreams.csproj");

var mcpTools = builder.AddPythonApp("mcp-tools", "../Aegis.McpTools", "run.py")
    .WithUv()
    .WithReference(nats)
    .WaitFor(nats)
    .WithHttpEndpoint(port: 8001, env: "PORT")
    .WithHttpHealthCheck("/health");

builder.AddDotnetProject("aegis-gateway", "../Aegis.Gateway/Aegis.Gateway.csproj")
    .WithReference(postgres)
    .WithReference(redis)
    .WithReference(nats)
    .WithReference(mockUpstreams)
    .WithReference(mcpTools)
    .WaitFor(postgres)
    .WaitFor(redis)
    .WaitFor(nats)
    .WithExternalHttpEndpoints();

builder.Build().Run();