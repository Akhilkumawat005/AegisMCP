using System.Collections.Concurrent;

namespace Aegis.Gateway.Resilience;

public sealed class GatewayMetricsStore
{
    private long _fallbackTriggeredTotal;
    private long _tpmRejectedTotal;
    private readonly ConcurrentDictionary<string, int> _circuitStates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _loadShedByTier = new(StringComparer.Ordinal);

    public void SetCircuitState(string dependency, int state) => _circuitStates[dependency] = state;

    public void IncrementFallback() => Interlocked.Increment(ref _fallbackTriggeredTotal);

    public void IncrementTpmRejected() => Interlocked.Increment(ref _tpmRejectedTotal);

    public void IncrementLoadShed(string priorityTier) =>
        _loadShedByTier.AddOrUpdate(priorityTier, 1, (_, current) => current + 1);

    public object GetSnapshot(IReadOnlyDictionary<string, object> concurrencyLimits) => new
    {
        circuit_breaker_state = _circuitStates.ToDictionary(kv => kv.Key, kv => kv.Value),
        circuit_state_legend = "0=Closed, 1=Open, 2=HalfOpen",
        fallback_triggered_total = Interlocked.Read(ref _fallbackTriggeredTotal),
        tpm_rejected_total = Interlocked.Read(ref _tpmRejectedTotal),
        load_shed_total = _loadShedByTier.ToDictionary(kv => kv.Key, kv => kv.Value),
        concurrency_limit = concurrencyLimits
    };
}