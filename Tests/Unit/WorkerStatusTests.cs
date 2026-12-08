using Backend.Hosting;

namespace Tests.Unit;

[Category("Unit")]
public sealed class WorkerStatusTests
{
    [Test]
    public void Starts_as_starting_then_reports_healthy()
    {
        var status = new WorkerStatus("email-outbox");
        Assert.That(status.Snapshot().State, Is.EqualTo("starting"));

        status.RecordSuccessfulPoll(DateTimeOffset.UtcNow);
        Assert.That(status.Snapshot().State, Is.EqualTo("healthy"));
    }

    [Test]
    public void A_failed_cycle_degrades_until_the_next_success()
    {
        var status = new WorkerStatus("email-outbox");
        status.RecordSuccessfulPoll(DateTimeOffset.UtcNow);
        status.RecordFailure();
        status.RecordFailure();
        Assert.Multiple(() =>
        {
            Assert.That(status.Snapshot().State, Is.EqualTo("degraded"));
            Assert.That(status.Snapshot().ConsecutiveFailures, Is.EqualTo(2));
        });

        status.RecordSuccessfulPoll(DateTimeOffset.UtcNow);
        Assert.That(status.Snapshot().State, Is.EqualTo("healthy"));
        Assert.That(status.Snapshot().ConsecutiveFailures, Is.Zero);
    }

    [Test]
    public void Disabled_workers_report_disabled_and_aggregate_counters()
    {
        var status = new WorkerStatus("attachment-cleanup");
        status.RecordDisabled();
        status.RecordBatchCompleted(DateTimeOffset.UtcNow, completed: 3, failed: 1, recovered: 2);

        var snapshot = status.Snapshot();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.State, Is.EqualTo("disabled"));
            Assert.That(snapshot.RowsCompleted, Is.EqualTo(3));
            Assert.That(snapshot.RowsFailed, Is.EqualTo(1));
            Assert.That(snapshot.LeaseRecoveries, Is.EqualTo(2));
        });
    }

    [Test]
    public void Registry_returns_one_status_per_worker()
    {
        var registry = new WorkerStatusRegistry();
        var first = registry.Get("email-outbox");
        Assert.That(registry.Get("email-outbox"), Is.SameAs(first));
        registry.Get("attachment-cleanup");
        Assert.That(registry.Snapshot().Select(worker => worker.Name),
            Is.EqualTo(new[] { "attachment-cleanup", "email-outbox" }));
    }
}
