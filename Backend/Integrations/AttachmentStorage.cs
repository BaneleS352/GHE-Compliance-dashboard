namespace Backend.Integrations;

/// <summary>
/// Provider boundary for opaque object references, private reads/writes/
/// deletes, and durable cleanup dispatch (plan §Phase 8). Implementations
/// never expose provider URLs or credentials; references are parsed by known
/// provider prefix only.
/// </summary>
public interface IAttachmentStorage
{
    /// <summary>Uploads bytes and returns the opaque storage reference.</summary>
    Task<string> UploadAsync(byte[] content, CancellationToken cancellationToken);

    /// <summary>Reads bytes for a validated opaque reference, or null when the object is missing.</summary>
    Task<byte[]?> ReadAsync(string storageReference, CancellationToken cancellationToken);

    /// <summary>Deletes the object for a validated opaque reference; returns false when missing.</summary>
    Task<bool> DeleteAsync(string storageReference, CancellationToken cancellationToken);
}

/// <summary>
/// Local/test adapter for the Azurite emulator. Blob names are random 32-character
/// hex strings behind `azurite:` references (current Node contract); the
/// container is private (no public access). Production storage must be a
/// managed provider decided before cutover — the emulator is not
/// production-grade (plan §Phase 8).
/// </summary>
public sealed class AzuriteAttachmentStorage : IAttachmentStorage
{
    public const string ReferencePrefix = "azurite:";

    private readonly Azure.Storage.Blobs.BlobContainerClient _container;

    public AzuriteAttachmentStorage(Azure.Storage.Blobs.BlobContainerClient container)
    {
        _container = container;
    }

    private bool _containerEnsured;

    public async Task<string> UploadAsync(byte[] content, CancellationToken cancellationToken)
    {
        if (!_containerEnsured)
        {
            // Create the private container on first upload in this process;
            // host startup must not depend on storage availability.
            try
            {
                await _container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            }
            catch (Azure.RequestFailedException exception) when (exception.Status == 409)
            {
                // Already exists (concurrent start).
            }

            _containerEnsured = true;
        }

        var key = GenerateKey();
        var blob = _container.GetBlobClient(key);
        await using var payload = new MemoryStream(content);
        await blob.UploadAsync(payload, cancellationToken: cancellationToken);
        return ReferencePrefix + key;
    }

    public async Task<byte[]?> ReadAsync(string storageReference, CancellationToken cancellationToken)
    {
        var key = ParseKey(storageReference);
        if (key is null)
        {
            return null;
        }

        var blob = _container.GetBlobClient(key);
        try
        {
            await using var download = await blob.OpenReadAsync(cancellationToken: cancellationToken);
            using var buffer = new MemoryStream();
            await download.CopyToAsync(buffer, cancellationToken);
            return buffer.ToArray();
        }
        catch (Azure.RequestFailedException exception) when (exception.Status == 404)
        {
            return null;
        }
    }

    public async Task<bool> DeleteAsync(string storageReference, CancellationToken cancellationToken)
    {
        var key = ParseKey(storageReference);
        if (key is null)
        {
            return false;
        }

        var response = await _container.GetBlobClient(key).DeleteIfExistsAsync(cancellationToken: cancellationToken);
        return response.Value;
    }

    private static string GenerateKey() =>
        string.Concat(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant());

    private static string? ParseKey(string? storageReference)
    {
        if (string.IsNullOrEmpty(storageReference) ||
            !storageReference.StartsWith(ReferencePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var key = storageReference[ReferencePrefix.Length..];
        return key.Length == 32 && key.All(char.IsAsciiHexDigit) ? key : null;
    }
}
