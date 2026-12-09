using Backend.Services;

namespace Tests.Unit;

[Category("Unit")]
public sealed class StaffOrganizationMapTests
{
    [Test]
    public void Parses_branch_to_short_code_pairs_case_insensitively()
    {
        var map = StaffOrganizationMap.Parse("""{"HOLLYWOODBETS":"HB","Bet Software":"BET"}""");
        Assert.Multiple(() =>
        {
            Assert.That(StaffOrganizationMap.ShortCodeFor(map, "hollywoodbets"), Is.EqualTo("HB"));
            Assert.That(StaffOrganizationMap.ShortCodeFor(map, " bet software "), Is.EqualTo("BET"));
            Assert.That(StaffOrganizationMap.ShortCodeFor(map, "unknown"), Is.Null);
        });
    }

    [Test]
    public void Empty_configuration_is_an_empty_map()
    {
        Assert.That(StaffOrganizationMap.Parse("").Count, Is.Zero);
        Assert.That(StaffOrganizationMap.Parse(null).Count, Is.Zero);
    }

    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("""{"HB":""}""")]
    [TestCase("""{"":"HB"}""")]
    [TestCase("""{"HB":1}""")]
    public void Malformed_mappings_are_rejected(string raw)
    {
        Assert.Throws<InvalidOperationException>(() => StaffOrganizationMap.Parse(raw));
    }
}
