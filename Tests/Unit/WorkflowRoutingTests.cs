using Backend.Services;

namespace Tests.Unit;

/// <summary>
/// Ports the 2-tier routing + date-parsing expectations from the workflow
/// suites: rule 1 below the high threshold, rule 2 at/above it (the medium
/// threshold stays stored/API-compatible but does not route), and the
/// impossible-calendar-date rejection in `parseDateSafe`.
/// </summary>
[Category("Unit")]
public sealed class WorkflowRoutingTests
{
    [TestCase(0, 1000, 1)]
    [TestCase(999, 1000, 1)]
    [TestCase(1000, 1000, 2)]
    [TestCase(1000.01, 1000, 2)]
    public void DetermineRuleId_uses_only_the_high_threshold(decimal value, decimal high, long expected)
    {
        // mediumThreshold is deliberately not passed: routing no longer uses
        // it (verified Node behavior, plan §Phase 6).
        Assert.That(WorkflowService.DetermineRuleId(value, high), Is.EqualTo(expected));
    }

    [TestCase("2026-02-28", true)]
    [TestCase("2024-02-29", true)] // leap year
    [TestCase("2026-02-29", false)] // impossible calendar date must not roll over
    [TestCase("2026-02-30", false)]
    [TestCase("2026-13-01", false)]
    [TestCase("", false)]
    [TestCase("   ", false)]
    [TestCase("not-a-date", false)]
    [TestCase("2026-01-15T10:30:00Z", true)]
    [TestCase("2026-01-15T10:30:00.123Z", true)]
    public void ParseDateSafe_rejects_impossible_dates(string? input, bool expected)
    {
        var parsed = WorkflowService.ParseDateSafe(input);
        Assert.That(parsed is not null, Is.EqualTo(expected), input);
    }

    [Test]
    public void ParseDateSafe_normalizes_calendar_dates_to_utc_midnight()
    {
        var parsed = WorkflowService.ParseDateSafe("2026-01-15");
        Assert.That(parsed, Is.Not.Null);
        Assert.That(parsed!.Value, Is.EqualTo(new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Test]
    public void ParseDateSafe_returns_null_for_null_input()
    {
        Assert.That(WorkflowService.ParseDateSafe(null), Is.Null);
    }
}
