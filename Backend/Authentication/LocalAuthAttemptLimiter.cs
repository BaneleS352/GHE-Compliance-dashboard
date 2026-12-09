using System.Collections.Concurrent;

namespace Backend.Authentication;

/// <summary>
/// Per-IP fixed-window budget for the local employee-authentication routes,
/// matching the retired backend's protocol: separate <c>start</c> (challenge
/// issue) and <c>verify</c> (challenge consumption) buckets of 10 requests per
/// 15 minutes, both reset after a successful verification, reset completion,
/// or enrollment. State is per API instance (like the retired in-memory
/// limiter) and keys on the connection address - never on forwarded headers.
/// </summary>
public sealed class LocalAuthAttemptLimiter(TimeProvider? timeProvider = null)
{
    public const int PermitLimit = 10;
    public const string StartBucket = "start";
    public const string VerifyBucket = "verify";
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<(string Bucket, string Client), Counter> _counters = new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public bool TryAcquire(string bucket, string client)
    {
        var now = _time.GetUtcNow();
        var counter = _counters.GetOrAdd((bucket, client), _ => new Counter(now));
        lock (counter)
        {
            if (now - counter.WindowStart >= Window)
            {
                counter.WindowStart = now;
                counter.Count = 0;
            }

            if (counter.Count >= PermitLimit)
            {
                return false;
            }

            counter.Count++;
            return true;
        }
    }

    /// <summary>Clears both buckets for the client after a successful flow.</summary>
    public void Reset(string client)
    {
        _counters.TryRemove((StartBucket, client), out _);
        _counters.TryRemove((VerifyBucket, client), out _);
    }

    private sealed class Counter(DateTimeOffset windowStart)
    {
        public DateTimeOffset WindowStart { get; set; } = windowStart;
        public int Count { get; set; }
    }
}
