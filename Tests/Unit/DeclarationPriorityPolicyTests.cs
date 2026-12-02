using Backend.Services;

namespace Tests.Unit;

/// <summary>
/// Port of the `declaration-priority.test.ts` behavior: the stored priority
/// label is derived from configured thresholds, never trusted from the client.
/// </summary>
[Category("Unit")]
public sealed class DeclarationPriorityPolicyTests
{
    [TestCase(0, 1000, 1000, "Low")]
    [TestCase(999, 1000, 1000, "Low")]
    [TestCase(1000, 1000, 1000, "High")]
    [TestCase(1500, 1000, 1000, "High")]
    [TestCase(500, 1000, 200, "Medium")]
    [TestCase(200, 1000, 200, "Medium")]
    [TestCase(199.99, 1000, 200, "Low")]
    public void ForValue_derives_expected_label(decimal value, decimal high, decimal medium, string expected)
    {
        Assert.That(DeclarationPriorityPolicy.ForValue(value, high, medium), Is.EqualTo(expected));
    }

    [Test]
    public void ForValue_ignores_client_priority_label()
    {
        // The derived label depends only on value + thresholds; the request
        // contract keeps the client label for compatibility but persistence
        // always uses the server-derived value.
        var derived = DeclarationPriorityPolicy.ForValue(50m, 1000m, 500m);
        Assert.That(derived, Is.EqualTo("Low"));
    }
}
