using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Npgsql;

namespace GheFixtures;

/// <summary>
/// One-time migration of legacy local-disk attachments into Azurite (port of
/// <c>NodejsBackend/src/services/legacyAttachmentMigration.ts</c> and its
/// script). Source files are never deleted; the database reference is updated
/// only when the row still holds the value that was migrated.
/// </summary>
internal static partial class AttachmentMigrationCommand
{
    private const string AzuritePrefix = "azurite:";
    private const long MaxLegacyFileBytes = 10 * 1024 * 1024;

    public static async Task<int> RunAsync(string[] args)
    {
        _ = args;
        var databaseUrl = FixtureEnv.Get("DATABASE_URL")
            ?? throw new InvalidOperationException("DATABASE_URL is required");
        var connectionString = FixtureEnv.Get("AZURITE_CONNECTION_STRING")
            ?? throw new InvalidOperationException("AZURITE_CONNECTION_STRING is required");
        var containerName = FixtureEnv.Get("AZURITE_CONTAINER") ?? "ghe-attachments";
        var uploadsDirectory = Path.GetFullPath(FixtureEnv.Get("UPLOADS_DIR") ?? "uploads");

        var container = new BlobServiceClient(connectionString).GetBlobContainerClient(containerName);
        await container.CreateIfNotExistsAsync();

        await using var connection = new NpgsqlConnection(PostgresUrl.Parse(databaseUrl));
        await connection.OpenAsync();

        var files = new List<(long Id, string StorageReference, string MimeType, long Size)>();
        await using (var list = new NpgsqlCommand(
            """
            SELECT id, "storageReference", "mimeType", size
            FROM "UploadedFile" ORDER BY id ASC
            """, connection))
        await using (var reader = await list.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                files.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3)));
            }
        }

        var legacy = files.Where(file => !IsAzuriteReference(file.StorageReference)).ToList();
        Console.WriteLine($"[INFO] Found {legacy.Count} attachment record(s) that are not stored in Azurite.");

        int migrated = 0, skipped = 0, failed = 0;
        foreach (var file in legacy)
        {
            var localPath = ContainedLegacyUploadPath(uploadsDirectory, file.StorageReference);
            if (localPath is null)
            {
                Console.WriteLine($"{{\"event\":\"attachment_migration_failed\",\"fileId\":\"{file.Id}\",\"reason\":\"invalid_legacy_path\"}}");
                failed++;
                continue;
            }

            string? reference = null;
            try
            {
                var uploadsRoot = ResolveRealPath(uploadsDirectory);
                var fileInfo = new FileInfo(localPath);
                var realFilePath = fileInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? fileInfo.FullName;
                var relativePath = Path.GetRelativePath(uploadsRoot, realFilePath);
                if (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    !fileInfo.Exists ||
                    fileInfo.Length > MaxLegacyFileBytes ||
                    fileInfo.Length != file.Size ||
                    relativePath.StartsWith("..", StringComparison.Ordinal) ||
                    Path.IsPathRooted(relativePath))
                {
                    throw new InvalidOperationException("legacy_file_not_a_contained_regular_file");
                }

                var contents = await File.ReadAllBytesAsync(realFilePath);
                if (contents.LongLength != file.Size)
                {
                    throw new InvalidOperationException("legacy_file_size_changed_during_migration");
                }

                reference = await UploadAsync(container, contents, file.MimeType);
                bool referenceUpdated;
                try
                {
                    await using var update = new NpgsqlCommand(
                        """
                        UPDATE "UploadedFile" SET "storageReference" = $1
                        WHERE id = $2 AND "storageReference" = $3
                        """, connection);
                    update.Parameters.AddWithValue(reference);
                    update.Parameters.AddWithValue(file.Id);
                    update.Parameters.AddWithValue(file.StorageReference);
                    referenceUpdated = await update.ExecuteNonQueryAsync() == 1;
                }
                catch
                {
                    // Ambiguous outcome: the row may have committed. Keep the
                    // blob so a committed reference never points at missing bytes.
                    reference = null;
                    throw;
                }

                if (!referenceUpdated)
                {
                    await DeleteAsync(container, reference);
                    reference = null;
                    Console.WriteLine($"{{\"event\":\"attachment_migration_skipped\",\"fileId\":\"{file.Id}\",\"reason\":\"record_changed_during_migration\"}}");
                    skipped++;
                    continue;
                }

                // Keep the source file as a recovery copy after changing the DB reference.
                reference = null;
                Console.WriteLine($"{{\"event\":\"attachment_migrated\",\"fileId\":\"{file.Id}\",\"size\":{contents.Length}}}");
                migrated++;
            }
            catch (Exception error)
            {
                if (reference is not null)
                {
                    try
                    {
                        await DeleteAsync(container, reference);
                    }
                    catch
                    {
                        // Preserve the original migration failure.
                    }
                }

                Console.WriteLine($"{{\"event\":\"attachment_migration_failed\",\"fileId\":\"{file.Id}\",\"reason\":\"{SafeErrorCode(error)}\"}}");
                failed++;
            }
        }

        Console.WriteLine($"[INFO] Azurite migration summary: migrated={migrated}, skipped={skipped}, failed={failed}.");
        return failed > 0 ? 1 : 0;
    }

    [GeneratedRegex("^[a-f0-9]{32}(?:\\.[a-zA-Z0-9]{1,10})?$")]
    private static partial Regex LegacyStoredName();

    [GeneratedRegex("^[a-f0-9]{32}$")]
    private static partial Regex AzuriteBlobName();

    private static bool IsAzuriteReference(string reference)
    {
        if (!reference.StartsWith(AzuritePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        return AzuriteBlobName().IsMatch(reference[AzuritePrefix.Length..]);
    }

    private static string? ContainedLegacyUploadPath(string uploadsDirectory, string storedPath)
    {
        if (!LegacyStoredName().IsMatch(storedPath))
        {
            return null;
        }

        var uploadsRoot = Path.GetFullPath(uploadsDirectory);
        var resolved = Path.GetFullPath(Path.Combine(uploadsRoot, storedPath));
        return resolved != uploadsRoot &&
               resolved.StartsWith(uploadsRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? resolved
            : null;
    }

    private static string ResolveRealPath(string path) =>
        new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);

    private static async Task<string> UploadAsync(
        BlobContainerClient container, byte[] contents, string mimeType)
    {
        var blobName = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        try
        {
            await using var stream = new MemoryStream(contents, writable: false);
            await container.GetBlockBlobClient(blobName).UploadAsync(stream, new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = mimeType },
            });
            return AzuritePrefix + blobName;
        }
        catch
        {
            try
            {
                await container.GetBlobClient(blobName).DeleteIfExistsAsync();
            }
            catch
            {
                // Opaque orphan: the original upload failure is the actionable error.
            }

            throw;
        }
    }

    private static async Task DeleteAsync(BlobContainerClient container, string reference)
    {
        if (!IsAzuriteReference(reference))
        {
            throw new InvalidOperationException("attachment_azurite_migration_required");
        }

        await container.GetBlobClient(reference[AzuritePrefix.Length..]).DeleteIfExistsAsync();
    }

    private static string SafeErrorCode(Exception error)
    {
        var value = error is NpgsqlException { SqlState: { Length: > 0 } sqlState }
            ? sqlState
            : error.GetType().Name;
        var cleaned = Regex.Replace(value, "[^a-zA-Z0-9_.-]", "");
        return cleaned.Length == 0 ? "UnknownError" : cleaned[..Math.Min(cleaned.Length, 64)];
    }
}
