using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Port of <c>routes/files.ts</c>: multipart upload (10 MiB bound),
/// authenticated blob download with safe attachment headers, and
/// transactional evidence deletion. Authorization precedes any blob access.</summary>
[ApiController]
[Route("api/files")]
public sealed class FilesController(
    FileService files,
    ICurrentUserContext currentUser) : ControllerBase
{
    [HttpPost("upload")]
    [RequestSizeLimit(11 * 1024 * 1024)]
    public async Task<ActionResult<DeclarationFileDto>> Upload(
        [FromForm] IFormFile? file,
        [FromForm] string? declarationId,
        CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        if (file is null || file.Length == 0)
        {
            throw DomainException.BadRequest("missing_file", "A file is required");
        }

        await using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancellationToken);
        var uploaded = await files.UploadAsync(
            user,
            new FileService.UploadInput(
                buffer.ToArray(),
                file.FileName,
                file.ContentType,
                declarationId ?? ""),
            cancellationToken);
        return Created($"/api/files/{uploaded.Id}", uploaded);
    }

    [HttpGet("{id:long}")]
    public async Task<IActionResult> Download(long id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        var download = await files.DownloadAsync(user, id, cancellationToken);
        if (download is null)
        {
            throw DomainException.NotFound("file_not_found", "File not found");
        }

        return File(download.Content, download.ContentType, download.FileName);
    }

    [HttpDelete("{id:long}")]
    public async Task<ActionResult<MessageResponse>> Delete(
        long id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        return Ok(await files.DeleteAsync(user, id, cancellationToken));
    }
}
