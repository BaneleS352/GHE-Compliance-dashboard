using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Port of <c>routes/reports.ts</c>: admin/approver report reads,
/// bounded XLSX export, and the password-protection route. Failure bodies are
/// stable and opaque (the Node 502 stderr leak is deliberately not carried
/// over — plan §Phase 7 known contract change).</summary>
[ApiController]
[Route("api/reports")]
public sealed class ReportsController(
    ReportService reports,
    DocumentProtectionService protection,
    ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet("status-breakdown")]
    public async Task<ActionResult<IReadOnlyList<StatusBreakdownRow>>> StatusBreakdown(
        [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? department, [FromQuery] string? status,
        CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await reports.GetStatusBreakdownAsync(user, from, to, department, status, cancellationToken));
    }

    [HttpGet("counterparty-concentration")]
    public async Task<ActionResult<IReadOnlyList<CounterpartyConcentrationRow>>> CounterpartyConcentration(
        [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? department, [FromQuery] string? status,
        CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await reports.GetCounterpartyConcentrationAsync(user, from, to, department, status, cancellationToken));
    }

    [HttpGet("sla")]
    public async Task<ActionResult<IReadOnlyList<SlaSummaryRow>>> Sla(
        [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? department, [FromQuery] string? status,
        CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await reports.GetSlaAsync(user, from, to, department, status, cancellationToken));
    }

    [HttpGet("high-value")]
    public async Task<ActionResult<IReadOnlyList<HighValueRow>>> HighValue(
        [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? department, [FromQuery] string? status,
        CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await reports.GetHighValueAsync(user, from, to, department, status, cancellationToken));
    }

    [HttpGet("list")]
    public async Task<ActionResult<IReadOnlyList<ReportListRow>>> List(
        [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? department, [FromQuery] string? status,
        [FromQuery] string? search, [FromQuery] string? limit, [FromQuery] string? offset,
        CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        var parsedLimit = int.TryParse(limit, out var limitValue) ? limitValue : 100;
        var parsedOffset = int.TryParse(offset, out var offsetValue) ? offsetValue : 0;
        return Ok(await reports.GetListAsync(user, from, to, department, status, search, parsedLimit, parsedOffset, cancellationToken));
    }

    [HttpGet("export")]
    public async Task<IActionResult> Export(
        [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? department, [FromQuery] string? status,
        [FromQuery] string? search, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        var export = await reports.ExportAsync(user, from, to, department, status, search, cancellationToken);
        return File(export.Content, export.ContentType, export.FileName);
    }

    [HttpPost("protect-document")]
    public async Task<IActionResult> ProtectDocument(
        [FromForm] IFormFile? file,
        [FromForm] string? password,
        [FromForm] string? filename,
        CancellationToken cancellationToken)
    {
        _ = await currentUser.RequireUserAsync(cancellationToken);
        if (file is null || file.Length == 0)
        {
            throw DomainException.BadRequest("invalid_file", "A document is required");
        }

        await using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancellationToken);
        var protectedBytes = await protection.ProtectAsync(buffer.ToArray(), password ?? "", cancellationToken);
        var contentType = DetectContentType(protectedBytes);
        var ext = contentType == "application/pdf" ? "pdf" : "xlsx";
        var safeName = SafeExportFilename(filename, ext);
        Response.Headers.ContentDisposition = $"attachment; filename=\"{safeName}\"";
        return File(protectedBytes, contentType);
    }

    private static string SafeExportFilename(string? raw, string ext)
    {
        var fallback = $"export.{ext}";
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        // Node parity: keep alnum/space/._-, collapse spaces, max 120 chars.
        var chars = raw.Trim().Select(ch => char.IsLetterOrDigit(ch) || ch is ' ' or '.' or '_' or '-' ? ch : '_').ToArray();
        var cleaned = new string(chars);
        while (cleaned.Contains("  ", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("  ", " ", StringComparison.Ordinal);
        }

        cleaned = cleaned.Trim().TrimEnd('.');
        if (cleaned.Length > 120)
        {
            cleaned = cleaned[..120].TrimEnd('.', ' ');
        }

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return fallback;
        }

        return cleaned.EndsWith($".{ext}", StringComparison.OrdinalIgnoreCase)
            ? cleaned
            : $"{cleaned}.{ext}";
    }

    private static string DetectContentType(byte[] content) =>
        content.Length >= 5 && content[0] == 0x25 && content[1] == 0x50
            ? "application/pdf"
            : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
}
