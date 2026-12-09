using Backend.Authentication;

namespace Tests.Unit;

[Category("Unit")]
public sealed class LocalAuthAttemptLimiterTests
{
    [Test]
    public void Each_bucket_allows_ten_requests_per_window()
    {
        var limiter = new LocalAuthAttemptLimiter(new MutableTimeProvider());
        for (var request = 0; request < LocalAuthAttemptLimiter.PermitLimit; request++)
        {
            Assert.That(limiter.TryAcquire(LocalAuthAttemptLimiter.StartBucket, "10.0.0.1"), Is.True);
        }

        Assert.That(limiter.TryAcquire(LocalAuthAttemptLimiter.StartBucket, "10.0.0.1"), Is.False);
        Assert.That(limiter.TryAcquire(LocalAuthAttemptLimiter.VerifyBucket, "10.0.0.1"), Is.True,
            "start and verify budgets are independent");
        Assert.That(limiter.TryAcquire(LocalAuthAttemptLimiter.StartBucket, "10.0.0.2"), Is.True,
            "budgets are per client address");
    }

    [Test]
    public void Successful_flow_reset_clears_both_buckets()
    {
        var limiter = new LocalAuthAttemptLimiter(new MutableTimeProvider());
        for (var request = 0; request < LocalAuthAttemptLimiter.PermitLimit; request++)
        {
            limiter.TryAcquire(LocalAuthAttemptLimiter.StartBucket, "10.0.0.1");
            limiter.TryAcquire(LocalAuthAttemptLimiter.VerifyBucket, "10.0.0.1");
        }

        Assert.That(limiter.TryAcquire(LocalAuthAttemptLimiter.VerifyBucket, "10.0.0.1"), Is.False);
        limiter.Reset("10.0.0.1");
        Assert.Multiple(() =>
        {
            Assert.That(limiter.TryAcquire(LocalAuthAttemptLimiter.StartBucket, "10.0.0.1"), Is.True);
            Assert.That(limiter.TryAcquire(LocalAuthAttemptLimiter.VerifyBucket, "10.0.0.1"), Is.True);
        });
    }

    [Test]
    public void Failed_attempts_do_not_reset_and_the_window_expires()
    {
        var time = new MutableTimeProvider();
        var limiter = new LocalAuthAttemptLimiter(time);
        for (var request = 0; request < LocalAuthAttemptLimiter.PermitLimit; request++)
        {
            limiter.TryAcquire(LocalAuthAttemptLimiter.VerifyBucket, "10.0.0.1");
        }

        Assert.That(limiter.TryAcquire(LocalAuthAttemptLimiter.VerifyBucket, "10.0.0.1"), Is.False);
        time.Advance(LocalAuthAttemptLimiter.Window);
        Assert.That(limiter.TryAcquire(LocalAuthAttemptLimiter.VerifyBucket, "10.0.0.1"), Is.True,
            "a new window restores the budget");
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-09T08:00:00Z");

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
