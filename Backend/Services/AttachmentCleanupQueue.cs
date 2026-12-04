using Backend.Database;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Durable attachment cleanup enqueue ported from
/// <c>services/attachmentCleanupQueue.ts</c>. Rows persist failed or deferred
/// blob deletions, including after a DB/blob partial failure, and the
/// database constraint accepts only `azurite:<32-hex>` references.
/// </summary>
public static class AttachmentCleanupQueue
{
    public const string AzuritePrefix = "azurite:";

    public static bool IsAzuriteReference(string? storageReference)
    {
        if (string.IsNullOrEmpty(storageReference) || !storageReference.StartsWith(AzuritePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var key = storageReference[AzuritePrefix.Length..];
        return key.Length == 32 && key.All(char.IsAsciiHexDigit);
    }

    /// <summary>Idempotent enqueue inside the caller's transaction.</summary>
    public static async Task EnqueueAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string storageReference,
        CancellationToken cancellationToken)
    {
        if (!IsAzuriteReference(storageReference))
        {
            throw DomainException.Unavailable(
                "legacy_attachment_reference",
                "Attachment storage migration required; ask an administrator to migrate existing uploads to Azurite");
        }

        const string sql = """
            INSERT INTO "AttachmentCleanupOutbox" ("storageReference", "updatedAt")
            VALUES ($1, now())
            ON CONFLICT ("storageReference") DO NOTHING
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(storageReference);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
