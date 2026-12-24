using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres")
    .WithDataVolume()
    .AddDatabase("aegisdb");

var redis = builder.AddRedis("redis");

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