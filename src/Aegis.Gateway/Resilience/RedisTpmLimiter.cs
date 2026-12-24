using StackExchange.Redis;

namespace Aegis.Gateway.Resilience;

public sealed record TpmReserveResult(bool Allowed, int RetryAfterSeconds, long RemainingTokens);

public sealed class RedisTpmLimiter(IConnectionMultiplexer redis)
{
    private const string ReserveLua = """
        local tpm = tonumber(ARGV[1])
        local burst = tonumber(ARGV[2])
        local needed = tonumber(ARGV[3])

        local t = redis.call('TIME')
        local now_ms = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)

        local stored_tokens = tonumber(redis.call('HGET', KEYS[1], 'tokens'))
        local last_ms = tonumber(redis.call('HGET', KEYS[1], 'last_ms'))

        if stored_tokens == nil or last_ms == nil then
            stored_tokens = burst
            last_ms = now_ms
        end

        local elapsed_ms = math.max(0, now_ms - last_ms)
        local refill_per_sec = tpm / 60.0
        local current = math.min(burst, stored_tokens + (elapsed_ms / 1000.0) * refill_per_sec)

        if current < needed then
            local deficit = needed - current
            local wait_sec = math.max(1, math.ceil(deficit / refill_per_sec))
            redis.call('HSET', KEYS[1], 'tokens', tostring(current), 'last_ms', tostring(now_ms))
            redis.call('EXPIRE', KEYS[1], 3600)
            return { 0, wait_sec, math.floor(current) }
        end

        local remaining = current - needed
        redis.call('HSET', KEYS[1], 'tokens', tostring(remaining), 'last_ms', tostring(now_ms))
        redis.call('EXPIRE', KEYS[1], 3600)
        return { 1, 0, math.floor(remaining) }
        """;

    private const string SettleLua = """
        local reserved = tonumber(ARGV[1])
        local actual = tonumber(ARGV[2])
        local burst = tonumber(ARGV[3])

        local stored_tokens = tonumber(redis.call('HGET', KEYS[1], 'tokens'))
        if stored_tokens == nil then
            stored_tokens = burst
        end

        local updated = math.min(burst, stored_tokens + (reserved - actual))
        redis.call('HSET', KEYS[1], 'tokens', tostring(updated))
        redis.call('EXPIRE', KEYS[1], 3600)
        return math.floor(updated)
        """;

    public async Task<TpmReserveResult> ReserveAsync(
        string tenantId,
        int tpmLimit,
        int burstCapacity,
        int worstCaseTokens)
    {
        var db = redis.GetDatabase();
        var key = (RedisKey)$"aegis:tpm:{tenantId}";
        var raw = (RedisResult[]?)await db.ScriptEvaluateAsync(
            ReserveLua,
            [key],
            [tpmLimit, burstCapacity, worstCaseTokens]);

        if (raw is null || raw.Length < 3)
        {
            return new TpmReserveResult(true, 0, burstCapacity);
        }

        return new TpmReserveResult(
            Allowed: (int)raw[0] == 1,
            RetryAfterSeconds: (int)raw[1],
            RemainingTokens: (long)raw[2]);
    }

    public async Task<long> SettleAsync(
        string tenantId,
        int reservedTokens,
        int actualTokens,
        int burstCapacity)
    {
        var db = redis.GetDatabase();
        var key = (RedisKey)$"aegis:tpm:{tenantId}";
        var result = await db.ScriptEvaluateAsync(
            SettleLua,
            [key],
            [reservedTokens, actualTokens, burstCapacity]);

        return (long)result;
    }
}