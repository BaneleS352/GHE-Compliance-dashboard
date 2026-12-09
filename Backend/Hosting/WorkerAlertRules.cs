namespace Backend.Hosting;

/// <summary>
/// Executable worker alert definitions. Thresholds are test defaults; an
/// operations owner must approve production SLO-based values (see
/// docs/OPERATIONS.md). Rules never include payload, recipient, or user data.
/// </summary>
public sealed record WorkerAlertRule(string Name, string Description, Func<WorkerHealthSnapshot, DateTimeOffset, bool> IsFiring);

public static class WorkerAlertRules
{
    /// <summary>Default window before "no successful poll" fires; must be a
    /// small multiple of the worker poll interval (5 seconds).</summary>
    public static readonly TimeSpan NoSuccessfulPollWindow = TimeSpan.FromMinutes(2);

    /// <summary>Consecutive failed cycles before sustained failure fires.</summary>
    public const int SustainedFailureThreshold = 3;

    /// <summary>Oldest queued row age before the queue-stale rule fires.</summary>
    public static readonly TimeSpan OldestQueueAgeLimit = TimeSpan.FromMinutes(15);

    public static readonly WorkerAlertRule NoSuccessfulPoll = new(
        "worker_no_successful_poll",
        "A worker has not completed a poll inside the configured interval.",
        (worker, now) => worker.State is not "disabled" &&
            (worker.LastSuccessfulPoll is null ||
             now - worker.LastSuccessfulPoll.Value > NoSuccessfulPollWindow));

    public static readonly WorkerAlertRule SustainedFailure = new(
        "worker_sustained_failure",
        "A worker has failed several consecutive poll cycles.",
        (worker, _) => worker.ConsecutiveFailures >= SustainedFailureThreshold);

    public static readonly WorkerAlertRule StaleQueue = new(
        "worker_queue_stale",
        "The oldest queued row exceeded the age limit.",
        (worker, _) => worker.OldestPendingSeconds is { } seconds && seconds > OldestQueueAgeLimit.TotalSeconds);

    public static readonly WorkerAlertRule ExhaustedRows = new(
        "worker_rows_exhausted",
        "Outbox rows exhausted their retry budget and need operator reconciliation.",
        (worker, _) => worker.ExhaustedRows > 0);

    public static IReadOnlyList<WorkerAlertRule> Rules { get; } =
        [NoSuccessfulPoll, SustainedFailure, StaleQueue, ExhaustedRows];

    /// <summary>Names of firing rules for a worker snapshot. An intentionally
    /// disabled optional integration never alerts (its queue is not being
    /// processed by design).</summary>
    public static IReadOnlyList<string> Evaluate(WorkerHealthSnapshot worker, DateTimeOffset now) =>
        worker.State == "disabled"
            ? []
            : Rules.Where(rule => rule.IsFiring(worker, now)).Select(rule => rule.Name).ToList();

    /// <summary>Names of firing rules across all registered workers.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> EvaluateAll(
        IEnumerable<WorkerHealthSnapshot> workers, DateTimeOffset now) =>
        workers
            .Select(worker => (worker.Name, Alerts: Evaluate(worker, now)))
            .Where(entry => entry.Alerts.Count > 0)
            .ToDictionary(entry => entry.Name, entry => entry.Alerts);
}
