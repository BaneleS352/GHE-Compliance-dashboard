using System.IO.Compression;
using System.Text.RegularExpressions;
using Backend.Contracts;
using Backend.Services;

namespace Tests.Unit;

/// <summary>
/// Verifies the minimal OOXML writer produces a structurally valid,
/// openable workbook (mirrors the `excelService` round-trip expectations in
/// the Node reports suites, minus the third-party parser).
/// </summary>
[Category("Unit")]
public sealed class ExcelExportServiceTests
{
    private static readonly ReportListRow Row = new(
        "GHE-2026-000123",
        "Nomvula Dlamini",
        "Marketing",
        "Hospitality",
        "Tsogo Sun Hotels",
        8500.50m,
        "2026-11-10",
        "2026-11-12",
        "Pending");

    [Test]
    public async Task Workbook_is_a_zip_with_required_parts()
    {
        var bytes = ExcelExportService.BuildDeclarationWorkbook([Row]);

        Assert.Multiple(() =>
        {
            Assert.That(bytes[..2], Is.EqualTo(new byte[] { 0x50, 0x4B }), "XLSX is a ZIP container");
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var names = archive.Entries.Select(entry => entry.FullName).ToList();
            Assert.That(names, Does.Contain("[Content_Types].xml"));
            Assert.That(names, Does.Contain("xl/workbook.xml"));
            Assert.That(names, Does.Contain("xl/worksheets/sheet1.xml"));
        });
    }

    [Test]
    public async Task Worksheet_contains_header_and_row_data()
    {
        var bytes = ExcelExportService.BuildDeclarationWorkbook([Row, Row with { Id = "GHE-2026-000124" }]);
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var sheet = archive.GetEntry("xl/worksheets/sheet1.xml");
        Assert.That(sheet, Is.Not.Null);
        using var reader = new StreamReader(sheet!.Open());
        var xml = await reader.ReadToEndAsync();

        Assert.Multiple(() =>
        {
            Assert.That(xml, Does.Contain("Declaration ID"));
            Assert.That(xml, Does.Contain("GHE-2026-000123"));
            Assert.That(xml, Does.Contain("GHE-2026-000124"));
            Assert.That(xml, Does.Contain("Nomvula Dlamini"));
            Assert.That(xml, Does.Contain("8500.5"));
        });
    }

    [Test]
    public async Task Empty_export_still_contains_header_row()
    {
        var bytes = ExcelExportService.BuildDeclarationWorkbook([]);
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var xml = await reader.ReadToEndAsync();
        Assert.That(xml, Does.Contain("Declaration ID"));
    }

    [Test]
    public async Task Cell_values_are_xml_escaped()
    {
        var hostile = Row with { Counterparty = "A & B <script>alert(1)</script>" };
        var bytes = ExcelExportService.BuildDeclarationWorkbook([hostile]);
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var xml = await reader.ReadToEndAsync();

        Assert.Multiple(() =>
        {
            Assert.That(xml, Does.Contain("A &amp; B"));
            Assert.That(xml, Does.Not.Contain("<script>"));
        });
    }

    [Test]
    public void Column_references_stay_in_range_for_wide_exports()
    {
        // The writer allocates column letters; verify the helper mapping is
        // consistent by checking the header row references exactly nine
        // columns for the declaration profile.
        var bytes = ExcelExportService.BuildDeclarationWorkbook([Row]);
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var xml = reader.ReadToEndAsync().Result;
        Assert.That(Regex.Matches(xml, "<c r=\"[A-Z]+1\"").Count, Is.EqualTo(9));
    }
}
