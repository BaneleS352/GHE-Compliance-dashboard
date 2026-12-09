using Backend.Hosting;

namespace Tests.Unit;

[Category("Unit")]
public sealed class WorkerAlertRulesTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-08T12:00:00Z");

    private static WorkerHealthSnapshot Snapshot(
        string state = "healthy",
        DateTimeOffset? lastSuccessfulPoll = null,
        int consecutiveFailures = 0,
        double? oldestPendingSeconds = null,
        long exhaustedRows = 0) =>
        new("email-outbox", state, lastSuccessfulPoll ?? Now, Now, consecutiveFailures, 0, 0, 0,
            oldestPendingSeconds, exhaustedRows);

    [Test]
    public void No_successful_poll_fires_after_the_window()
    {
        Assert.That(WorkerAlertRules.Evaluate(Snapshot(lastSuccessfulPoll: Now - TimeSpan.FromMinutes(5)), Now),
            Does.Contain("worker_no_successful_poll"));
        Assert.That(WorkerAlertRules.Evaluate(Snapshot(lastSuccessfulPoll: Now - TimeSpan.FromSeconds(30)), Now),
            Does.Not.Contain("worker_no_successful_poll"));
    }

    [Test]
    public void Sustained_failure_fires_at_the_threshold_and_recovers()
    {
        Assert.That(WorkerAlertRules.Evaluate(Snapshot(state: "degraded", consecutiveFailures: 2), Now),
            Does.Not.Contain("worker_sustained_failure"));
        Assert.That(WorkerAlertRules.Evaluate(Snapshot(state: "degraded", consecutiveFailures: 3), Now),
            Does.Contain("worker_sustained_failure"));
    }

    [Test]
    public void Stale_queue_and_exhausted_rows_fire_from_queue_signals()
    {
        Assert.That(WorkerAlertRules.Evaluate(Snapshot(oldestPendingSeconds: 60), Now),
            Does.Not.Contain("worker_queue_stale"));
        Assert.That(WorkerAlertRules.Evaluate(Snapshot(oldestPendingSeconds: 20 * 60), Now),
            Does.Contain("worker_queue_stale"));
        Assert.That(WorkerAlertRules.Evaluate(Snapshot(exhaustedRows: 1), Now),
            Does.Contain("worker_rows_exhausted"));
    }

    [Test]
    public void Disabled_optional_integration_never_alerts()
    {
        var disabled = Snapshot(
            state: "disabled",
            lastSuccessfulPoll: Now - TimeSpan.FromDays(1),
            oldestPendingSeconds: 3600);
        Assert.That(WorkerAlertRules.Evaluate(disabled, Now), Is.Empty);
    }

    [Test]
    public void EvaluateAll_reports_only_workers_with_firing_rules()
    {
        var healthy = Snapshot();
        var stale = Snapshot(oldestPendingSeconds: 20 * 60) with { Name = "attachment-cleanup" };
        var alerts = WorkerAlertRules.EvaluateAll([healthy, stale], Now);
        Assert.Multiple(() =>
        {
            Assert.That(alerts.Keys, Is.EquivalentTo(new[] { "attachment-cleanup" }));
            Assert.That(alerts["attachment-cleanup"], Does.Contain("worker_queue_stale"));
        });
    }
}
