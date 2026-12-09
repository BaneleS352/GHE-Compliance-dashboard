using System.Diagnostics.Metrics;

namespace Backend.Services;

/// <summary>
/// OpenTelemetry-compatible meter for best-effort notification work. A failed
/// enqueue never undoes the primary workflow decision, so the counter is the
/// safe operational signal (no recipient, declaration id, or template text).
/// </summary>
public static class NotificationMetrics
{
    public const string MeterName = "Ghe.Notifications";

    public static readonly Meter Meter = new(MeterName, "1.0");

    private static readonly Counter<long> Enqueued = Meter.CreateCounter<long>(
        "ghe.notifications.enqueue.succeeded", description: "Notification outbox rows enqueued inside a workflow transaction.");
    private static readonly Counter<long> EnqueueFailed = Meter.CreateCounter<long>(
        "ghe.notifications.enqueue.failed", description: "Notification enqueues rolled back to their savepoint; the primary operation succeeded.");
    private static readonly Counter<long> Skipped = Meter.CreateCounter<long>(
        "ghe.notifications.enqueue.skipped", description: "Notification enqueues skipped because delivery is disabled or no template/recipient applies.");

    public static void RecordEnqueued(string notificationEvent) =>
        Enqueued.Add(1, new KeyValuePair<string, object?>("event", notificationEvent));

    public static void RecordEnqueueFailed(string notificationEvent, string errorClass) =>
        EnqueueFailed.Add(1, new KeyValuePair<string, object?>("event", notificationEvent),
            new KeyValuePair<string, object?>("error_class", errorClass));

    public static void RecordSkipped(string notificationEvent, string reason) =>
        Skipped.Add(1, new KeyValuePair<string, object?>("event", notificationEvent),
            new KeyValuePair<string, object?>("reason", reason));
}
