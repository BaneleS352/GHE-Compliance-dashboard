using Backend.Database;

namespace Backend.Integrations;

/// <summary>
/// Development-only stand-in registered when no Azurite endpoint is
/// configured, so the API host starts cleanly without storage. Upload/read
/// attempts fail with a clear configuration error; delete is a harmless
/// no-op for the cleanup worker.
/// </summary>
public sealed class NullAttachmentStorage : IAttachmentStorage
{
    public Task<string> UploadAsync(byte[] content, CancellationToken cancellationToken) =>
        throw DomainException.Unavailable(
            "storage_not_configured",
            "Attachment storage is not configured; set the Azurite connection string or configure a production provider.");

    public Task<byte[]?> ReadAsync(string storageReference, CancellationToken cancellationToken) =>
        throw DomainException.Unavailable(
            "storage_not_configured",
            "Attachment storage is not configured; set the Azurite connection string or configure a production provider.");

    public Task<bool> DeleteAsync(string storageReference, CancellationToken cancellationToken) =>
        Task.FromResult(false);
}
