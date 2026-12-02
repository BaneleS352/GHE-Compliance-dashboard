using System.Text;
using System.Diagnostics;
using Backend.Database;

namespace Backend.Services;

/// <summary>
/// Document protection adapter ported from <c>services/documentProtection.ts</c>:
/// detects PDF/XLSX by magic bytes (never the filename or declared MIME),
/// validates the 8–128 character password, invokes the pinned Python sidecar
/// with the password via environment (never argv/logs/persisted state), uses
/// random temporary paths, and NEVER falls back to returning the unprotected
/// input. Failure responses are opaque — no subprocess stderr reaches callers.
/// </summary>
public sealed class DocumentProtectionService
{
    private const int MaxBytes = 10 * 1024 * 1024;

    public async Task<byte[]> ProtectAsync(
        byte[] content, string password, CancellationToken cancellationToken)
    {
        if (content.Length == 0)
        {
            throw DomainException.BadRequest("invalid_file", "A document is required");
        }

        if (content.Length > MaxBytes)
        {
            throw DomainException.PayloadTooLarge("file_too_large", "Document exceeds the 10 MiB limit");
        }

        if (string.IsNullOrEmpty(password) || password.Length is < 8 or > 128)
        {
            throw DomainException.BadRequest("invalid_password", "Password must be 8-128 characters");
        }

        var kind = DetectKind(content);
        if (kind is null)
        {
            throw DomainException.UnsupportedMedia("unsupported_document_type", "Only PDF and XLSX documents are supported");
        }

        var pythonExecutable = Environment.GetEnvironmentVariable("GHE_PROTECT_PYTHON");
        var scriptPath = Environment.GetEnvironmentVariable("GHE_PROTECT_SCRIPT");
        if (string.IsNullOrWhiteSpace(pythonExecutable) || string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath))
        {
            throw DomainException.Unavailable(
                "protection_unavailable", "Document protection is temporarily unavailable");
        }

        var tempDirectory = Path.Combine(Path.GetTempPath(), $"ghe-protect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        try
        {
            var inputExtension = kind == "pdf" ? ".pdf" : ".xlsx";
            var inputPath = Path.Combine(tempDirectory, $"in-{Guid.NewGuid():N}{inputExtension}");
            var outputPath = Path.Combine(tempDirectory, $"out-{Guid.NewGuid():N}{inputExtension}");
            await File.WriteAllBytesAsync(inputPath, content, cancellationToken);

            var startInfo = new ProcessStartInfo
            {
                FileName = pythonExecutable,
                ArgumentList =
                {
                    scriptPath,
                    inputPath,
                    outputPath,
                    kind,
                },
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            startInfo.Environment["GHE_DOC_PASSWORD"] = password;

            using var process = new Process { StartInfo = startInfo };
            var stderr = new StringBuilder();
            process.ErrorDataReceived += (_, args) =>
            {
                if (args.Data is not null)
                {
                    _ = stderr.AppendLine(args.Data);
                }
            };
            if (!process.Start())
            {
                throw DomainException.UpstreamFailure("protection_failed", "Document protection failed");
            }

            process.BeginErrorReadLine();
            await process.WaitForExitAsync(cancellationToken);

            if (process.ExitCode != 0)
            {
                // Log only a sanitized failure category; never return stderr.
                throw DomainException.UpstreamFailure(
                    "protection_failed", "Document protection failed");
            }

            if (!File.Exists(outputPath))
            {
                throw DomainException.UpstreamFailure("protection_failed", "Document protection failed");
            }

            return await File.ReadAllBytesAsync(outputPath, cancellationToken);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of random temporary paths.
            }
        }
    }

    private static string? DetectKind(byte[] content)
    {
        if (content.Length >= 5 &&
            content[0] == 0x25 && content[1] == 0x50 && content[2] == 0x44 && content[3] == 0x46 && content[4] == 0x2D)
        {
            return "pdf";
        }

        // ZIP signature (XLSX is a ZIP container).
        if (content.Length >= 4 &&
            content[0] == 0x50 && content[1] == 0x4B && content[2] == 0x03 && content[3] == 0x04)
        {
            return "xlsx";
        }

        return null;
    }
}
