using System.Collections.Concurrent;

namespace Aegis.Gateway.Resilience;

public sealed class VegasConcurrencyLimiter(
    string dependencyName,
    int initialLimit = 6,
    int minLimit = 4,
    int maxLimit = 200)
{
    private readonly Lock _lock = new();
    private int _limit = initialLimit;
    private int _inFlight;
    private double _baselineRttMs = double.MaxValue;
    private double _windowRttSumMs;
    private int _windowSamples;
    private int _windowFailures;
    private DateTimeOffset _windowStart = DateTimeOffset.UtcNow;

    public string DependencyName { get; } = dependencyName;

    public bool TryAcquire(string priorityTier, out int currentInFlight, out int currentLimit)
    {
        lock (_lock)
        {
            currentLimit = _limit;
            var tierCap = priorityTier switch
            {
                "Tier-0" => _limit,
                "Tier-2" => Math.Max(1, (int)Math.Floor(_limit * 0.50)),
                _ => Math.Max(2, (int)Math.Floor(_limit * 0.80))
            };

            if (_inFlight >= tierCap)
            {
                currentInFlight = _inFlight;
                return false;
            }

            _inFlight++;
            currentInFlight = _inFlight;
            return true;
        }
    }

    public void Release(double rttMs, bool isOverloadFailure)
    {
        lock (_lock)
        {
            if (_inFlight > 0) _inFlight--;

            var clampedRtt = Math.Max(0.5, rttMs);
            if (!isOverloadFailure && clampedRtt < _baselineRttMs)
            {
                _baselineRttMs = clampedRtt;
            }

            _windowRttSumMs += clampedRtt;
            _windowSamples++;
            if (isOverloadFailure) _windowFailures++;

            var now = DateTimeOffset.UtcNow;
            if ((now - _windowStart).TotalSeconds < 1.0 || _windowSamples < 3)
            {
                return;
            }

            var avgRtt = _windowRttSumMs / _windowSamples;
            var baseline = _baselineRttMs == double.MaxValue ? avgRtt : _baselineRttMs;

            // TCP Vegas queue estimate: Q = L * (1 - RTT_baseline / RTT_current)
            var queueEstimate = _limit * (1.0 - Math.Min(1.0, baseline / Math.Max(avgRtt, 0.5)));
            var logL = Math.Log10(Math.Max(10, _limit));
            var alpha = 3.0 * logL;
            var beta = 6.0 * logL;

            if (_windowFailures > 0 || queueEstimate > beta)
            {
                // Multiplicative decrease on congestion or overload failures
                _limit = Math.Max(minLimit, (int)Math.Floor(_limit * 0.85));
            }
            else if (queueEstimate < alpha)
            {
                // Additive increase when queues are healthy
                _limit = Math.Min(maxLimit, _limit + 1);
            }

            // Gentle baseline drift so long-term hardware/network changes don't freeze baseline
            _baselineRttMs = baseline * 1.02;
            _windowRttSumMs = 0;
            _windowSamples = 0;
            _windowFailures = 0;
            _windowStart = now;
        }
    }

    public object GetStats()
    {
        lock (_lock)
        {
            return new
            {
                limit = _limit,
                in_flight = _inFlight,
                baseline_rtt_ms = _baselineRttMs == double.MaxValue ? 0 : Math.Round(_baselineRttMs, 2)
            };
        }
    }
}

public sealed class VegasConcurrencyRegistry
{
    private readonly ConcurrentDictionary<string, VegasConcurrencyLimiter> _limiters = new(StringComparer.Ordinal);

    public VegasConcurrencyLimiter GetOrCreate(string dependency) =>
        _limiters.GetOrAdd(dependency, name => new VegasConcurrencyLimiter(name));

    public IReadOnlyDictionary<string, object> GetAllStats() =>
        _limiters.ToDictionary(kv => kv.Key, kv => kv.Value.GetStats());
}