using System.Collections.Concurrent;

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
    long LeaseRecoveries);

/// <summary>
/// Thread-safe per-worker status used by the hosted workers and the aggregate
/// health endpoint. States: <c>starting</c> (no poll yet), <c>disabled</c>
/// (integration intentionally off), <c>healthy</c>, or <c>degraded</c> (the
/// last cycle failed).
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
    }

    public void RecordFailure()
    {
        lock (_gate)
        {
            _consecutiveFailures++;
        }
    }

    public void RecordDisabled()
    {
        lock (_gate)
        {
            _disabled = true;
        }
    }

    public WorkerHealthSnapshot Snapshot()
    {
        lock (_gate)
        {
            var state = _disabled
                ? "disabled"
                : _lastSuccessfulPoll is null
                    ? "starting"
                    : _consecutiveFailures > 0
                        ? "degraded"
                        : "healthy";
            return new WorkerHealthSnapshot(
                Name, state, _lastSuccessfulPoll, _lastBatchCompleted,
                _consecutiveFailures, _rowsCompleted, _rowsFailed, _leaseRecoveries);
        }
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
