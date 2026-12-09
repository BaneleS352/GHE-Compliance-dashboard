using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Backend.Hosting;

/// <summary>
/// Aggregate health of one background worker. Deliberately payload-free:
/// no queue rows, email addresses, storage references, or provider messages.
/// </summary>
public sealed record WorkerHealthSnapshot(
    string Name,
    string State,
    DateTimeOffset? LastSuccessfulPoll,
    DateTimeOffset? LastBatchCompleted,
    int ConsecutiveFailures,
    long RowsCompleted,
    long RowsFailed,
    long LeaseRecoveries,
    double? OldestPendingSeconds,
    long ExhaustedRows);

/// <summary>
/// Thread-safe per-worker status used by the hosted workers and the aggregate
/// health endpoint. States: <c>starting</c> (no poll yet), <c>disabled</c>
/// (integration intentionally off), <c>healthy</c>, or <c>degraded</c> (the
/// last cycle failed). Counters are also exported through
/// <see cref="WorkerMetrics"/> for deployment telemetry.
/// </summary>
public sealed class WorkerStatus(string name)
{
    private readonly object _gate = new();
    private DateTimeOffset? _lastSuccessfulPoll;
    private DateTimeOffset? _lastBatchCompleted;
    private int _consecutiveFailures;
    private long _rowsCompleted;
    private long _rowsFailed;
    private long _leaseRecoveries;
    private double? _oldestPendingSeconds;
    private long _exhaustedRows;
    private bool _disabled;

    public string Name { get; } = name;

    public void RecordSuccessfulPoll(DateTimeOffset at)
    {
        lock (_gate)
        {
            _lastSuccessfulPoll = at;
            _consecutiveFailures = 0;
            _disabled = false;
        }

        WorkerMetrics.PollSucceeded(Name);
    }

    public void RecordBatchCompleted(DateTimeOffset at, int completed, int failed, long recovered)
    {
        lock (_gate)
        {
            _lastBatchCompleted = at;
            _rowsCompleted += completed;
            _rowsFailed += failed;
            _leaseRecoveries += recovered;
        }

        WorkerMetrics.BatchCompleted(Name, completed, failed, recovered);
    }

    public void RecordFailure()
    {
        lock (_gate)
        {
            _consecutiveFailures++;
        }

        WorkerMetrics.PollFailed(Name);
    }

    public void RecordDisabled()
    {
        lock (_gate)
        {
            _disabled = true;
        }

        WorkerMetrics.Disabled(Name);
    }

    /// <summary>Queue-derived signals: age of the oldest queued row and rows
    /// that exhausted their retry budget (operator reconciliation).</summary>
    public void RecordQueue(double? oldestPendingSeconds, long exhaustedRows)
    {
        lock (_gate)
        {
            _oldestPendingSeconds = oldestPendingSeconds;
            _exhaustedRows = exhaustedRows;
        }

        WorkerMetrics.QueueObserved(Name, oldestPendingSeconds, exhaustedRows);
    }

    public WorkerHealthSnapshot Snapshot()
    {
        lock (_gate)
        {
            // A failure is reported as degraded even before the first
            // successful poll, so a worker that never starts healthy is not
            // indistinguishable from one that has not run yet.
            var state = _disabled
                ? "disabled"
                : _consecutiveFailures > 0
                    ? "degraded"
                    : _lastSuccessfulPoll is null
                        ? "starting"
                        : "healthy";
            return new WorkerHealthSnapshot(
                Name, state, _lastSuccessfulPoll, _lastBatchCompleted,
                _consecutiveFailures, _rowsCompleted, _rowsFailed, _leaseRecoveries,
                _oldestPendingSeconds, _exhaustedRows);
        }
    }
}

/// <summary>
/// OpenTelemetry-compatible meter for worker activity. Instruments carry a
/// <c>worker</c> tag and no user-identifying values, so a collector can alert
/// on stalled or failing workers without exposing queue payloads.
/// </summary>
public static class WorkerMetrics
{
    public const string MeterName = "Ghe.Workers";

    public static readonly Meter Meter = new(MeterName, "1.0");

    private static readonly Counter<long> PollsSucceeded = Meter.CreateCounter<long>(
        "ghe.workers.polls.succeeded", description: "Worker poll cycles that completed without an unhandled failure.");
    private static readonly Counter<long> PollsFailed = Meter.CreateCounter<long>(
        "ghe.workers.polls.failed", description: "Worker poll cycles that ended in an unhandled failure.");
    private static readonly Counter<long> RowsCompleted = Meter.CreateCounter<long>(
        "ghe.workers.rows.completed", description: "Outbox rows processed successfully.");
    private static readonly Counter<long> RowsFailed = Meter.CreateCounter<long>(
        "ghe.workers.rows.failed", description: "Outbox rows whose provider operation failed and was retried or exhausted.");
    private static readonly Counter<long> LeasesRecovered = Meter.CreateCounter<long>(
        "ghe.workers.leases.recovered", description: "Stale worker leases returned to the queue.");
    private static readonly Counter<long> DisabledWorkers = Meter.CreateCounter<long>(
        "ghe.workers.disabled", description: "Worker starts skipped because the optional integration is disabled.");
    private static readonly Histogram<double> QueueAge = Meter.CreateHistogram<double>(
        "ghe.workers.queue.oldest", unit: "s", description: "Age of the oldest queued outbox row per poll.");
    private static readonly Counter<long> Exhausted = Meter.CreateCounter<long>(
        "ghe.workers.rows.exhausted", description: "Outbox rows that exhausted their retry budget.");

    public static void PollSucceeded(string worker) => PollsSucceeded.Add(1, new KeyValuePair<string, object?>("worker", worker));

    public static void PollFailed(string worker) => PollsFailed.Add(1, new KeyValuePair<string, object?>("worker", worker));

    public static void BatchCompleted(string worker, int completed, int failed, long recovered)
    {
        var tag = new KeyValuePair<string, object?>("worker", worker);
        if (completed > 0) RowsCompleted.Add(completed, tag);
        if (failed > 0) RowsFailed.Add(failed, tag);
        if (recovered > 0) LeasesRecovered.Add(recovered, tag);
    }

    public static void Disabled(string worker) => DisabledWorkers.Add(1, new KeyValuePair<string, object?>("worker", worker));

    public static void QueueObserved(string worker, double? oldestPendingSeconds, long exhaustedRows)
    {
        var tag = new KeyValuePair<string, object?>("worker", worker);
        if (oldestPendingSeconds is { } seconds) QueueAge.Record(seconds, tag);
        if (exhaustedRows > 0) Exhausted.Add(exhaustedRows, tag);
    }
}

/// <summary>Registry backing the aggregate worker health endpoint.</summary>
public sealed class WorkerStatusRegistry
{
    private readonly ConcurrentDictionary<string, WorkerStatus> _workers = new(StringComparer.Ordinal);

    public WorkerStatus Get(string name) => _workers.GetOrAdd(name, key => new WorkerStatus(key));

    public IReadOnlyList<WorkerHealthSnapshot> Snapshot() =>
        _workers.Values.Select(worker => worker.Snapshot()).OrderBy(worker => worker.Name, StringComparer.Ordinal).ToList();
}
