using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres")
    .WithDataVolume()
    .AddDatabase("aegisdb");

var redis = builder.AddRedis("redis");

var keycloakRealmDir = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "..", "infra", "keycloak"));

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
    .WithHttpEndpoint(port: 8474, targetPort: 8474, name: "control")
    .WithEndpoint(port: 8666, targetPort: 8666, name: "llm-proxy");

var mockUpstreams = builder.AddDotnetProject(
    "mock-upstreams",
    "../Aegis.MockUpstreams/Aegis.MockUpstreams.csproj");

var mcpTools = builder.AddPythonApp("mcp-tools", "../Aegis.McpTools", "run.py")
    .WithUv()
    .WithHttpEndpoint(port: 8001, env: "PORT")
    .WithHttpHealthCheck("/health");

builder.AddDotnetProject("aegis-gateway", "../Aegis.Gateway/Aegis.Gateway.csproj")
    .WithReference(postgres)
    .WithReference(redis)
    .WithReference(mockUpstreams)
    .WithReference(mcpTools)
    .WithExternalHttpEndpoints();

builder.Build().Run();