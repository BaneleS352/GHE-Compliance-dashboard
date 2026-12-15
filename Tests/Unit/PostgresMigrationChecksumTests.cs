using System.Text;
using Backend.Database;

namespace Tests.Unit;

[TestFixture]
public sealed class PostgresMigrationChecksumTests
{
    [Test]
    public void Migration_checksum_is_stable_across_line_endings_and_accepts_legacy_hashes()
    {
        const string linuxSql = "-- migration fixture\nSELECT 1;\n";
        var windowsSql = linuxSql.Replace("\n", "\r\n", StringComparison.Ordinal);
        var linuxBytes = Encoding.UTF8.GetBytes(linuxSql);
        var windowsBytes = Encoding.UTF8.GetBytes(windowsSql);

        var canonicalChecksum = PostgresMigrationRunner.ComputeChecksum(linuxBytes);
        var linuxLegacyChecksums = PostgresMigrationRunner.GetLegacyChecksums(linuxSql, linuxBytes);
        var windowsLegacyChecksums = PostgresMigrationRunner.GetLegacyChecksums(windowsSql, windowsBytes);
        var linuxOriginalChecksum = PostgresMigrationRunner.ComputeChecksum(linuxBytes);
        var windowsOriginalChecksum = PostgresMigrationRunner.ComputeChecksum(windowsBytes);
        var changedChecksum = PostgresMigrationRunner.ComputeChecksum(
            Encoding.UTF8.GetBytes(linuxSql.Replace("SELECT 1", "SELECT 2", StringComparison.Ordinal)));

        Assert.Multiple(() =>
        {
            Assert.That(PostgresMigrationRunner.NormalizeSqlLineEndings(windowsSql), Is.EqualTo(linuxSql));
            Assert.That(windowsOriginalChecksum, Is.Not.EqualTo(linuxOriginalChecksum));
            Assert.That(
                PostgresMigrationRunner.IsChecksumMatch(windowsOriginalChecksum, canonicalChecksum, linuxLegacyChecksums),
                Is.True,
                "A Windows-applied checksum remains valid when checked by Linux.");
            Assert.That(
                PostgresMigrationRunner.IsChecksumMatch(linuxOriginalChecksum, canonicalChecksum, windowsLegacyChecksums),
                Is.True,
                "A Linux-applied checksum remains valid when checked by Windows.");
            Assert.That(
                PostgresMigrationRunner.IsChecksumMatch(changedChecksum, canonicalChecksum, windowsLegacyChecksums),
                Is.False,
                "Content changes still fail checksum validation.");
        });
    }
}
