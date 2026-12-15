using Backend.Services;
using Microsoft.Extensions.Configuration;

namespace Tests.Unit;

[Category("Unit")]
public sealed class StaffOrganizationMapTests
{
    [Test]
    public void Parses_company_to_short_code_pairs_case_insensitively()
    {
        var map = StaffOrganizationMap.Parse("""{"Hollywoodbets Group":"HB","BET Software (Pty) Ltd":"BET"}""");
        Assert.Multiple(() =>
        {
            Assert.That(StaffOrganizationMap.ShortCodeFor(map, "HOLLYWOODBETS GROUP"), Is.EqualTo("HB"));
            Assert.That(StaffOrganizationMap.ShortCodeFor(map, " bet software (pty) ltd "), Is.EqualTo("BET"));
            Assert.That(StaffOrganizationMap.ShortCodeFor(map, "unknown"), Is.Null);
        });
    }

    [Test]
    public void Canonical_company_map_takes_precedence_with_legacy_fallback()
    {
        var legacyOnly = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [StaffOrganizationMap.SettingName] = "",
            [StaffOrganizationMap.LegacySettingName] = "legacy",
        }).Build();
        var both = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [StaffOrganizationMap.SettingName] = "company",
            [StaffOrganizationMap.LegacySettingName] = "legacy",
        }).Build();

        Assert.Multiple(() =>
        {
            Assert.That(StaffOrganizationMap.ConfigurationValue(legacyOnly), Is.EqualTo("legacy"));
            Assert.That(StaffOrganizationMap.ConfigurationValue(both), Is.EqualTo("company"));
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
