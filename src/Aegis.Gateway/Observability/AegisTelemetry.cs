using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Aegis.Gateway.Observability;

public static class AegisTelemetry
{
    public const string SourceName = "AegisMCP.Gateway";
    public const string Version = "0.5.0";

    public static readonly ActivitySource ActivitySource = new(SourceName, Version);
    public static readonly Meter Meter = new(SourceName, Version);

    public static readonly Counter<long> RequestsTotal =
        Meter.CreateCounter<long>("aegis_requests_total", description: "Total requests handled by AegisMCP");

    public static readonly Counter<long> FallbackSuccessTotal =
        Meter.CreateCounter<long>("aegis_fallback_success_total", description: "Requests rescued by backup LLM provider");

    public static readonly Counter<long> LoadShedTotal =
        Meter.CreateCounter<long>("aegis_load_shed_total", description: "Requests shed by priority adaptive concurrency limiter");

    public static readonly Counter<long> TokensTotal =
        Meter.CreateCounter<long>("aegis_tokens_total", description: "Settled LLM tokens consumed per tenant");

    public static readonly Histogram<double> LlmTtftSeconds =
        Meter.CreateHistogram<double>("aegis_llm_ttft_seconds", unit: "s", description: "Time to first token or headers from LLM provider");
}