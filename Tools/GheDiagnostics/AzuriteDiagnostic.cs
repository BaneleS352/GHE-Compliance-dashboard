using Azure;
using Azure.Storage.Blobs;

namespace GheDiagnostics;

/// <summary>
/// Read-only attachment-storage preflight: an authenticated blob-service call
/// and container access check. It never uploads, overwrites, or deletes data;
/// a create/delete probe would need an explicitly disposable container.
/// </summary>
public static class AzuriteDiagnostic
{
    public static async Task<DiagnosticReport> RunAsync(
        BlobServiceClient serviceClient, string container, CancellationToken cancellationToken)
    {
        var stages = new List<DiagnosticStage>();
        void Stage(string name, bool passed, string code, string? hint = null) =>
            stages.Add(new DiagnosticStage(name, passed, code, hint));

        try
        {
            await serviceClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            Stage("service", true, "authenticated");
        }
        catch (RequestFailedException exception)
        {
            Stage("service", false, exception.ErrorCode switch
            {
                "AuthenticationFailed" or "AuthorizationFailure" or "AuthorizationPermissionMismatch" => "authorization_failed",
                "InvalidAuthenticationInfo" => "authentication_failed",
                _ => $"service_error_{exception.Status}",
            }, "Check AZURITE_CONNECTION_STRING and that the storage emulator is running.");
            return new DiagnosticReport("azurite", stages);
        }
        catch (Exception)
        {
            Stage("service", false, "network_error", "The blob endpoint could not be reached.");
            return new DiagnosticReport("azurite", stages);
        }

        try
        {
            var containerClient = serviceClient.GetBlobContainerClient(container);
            var exists = await containerClient.ExistsAsync(cancellationToken);
            Stage("container", exists.Value, exists.Value ? "container_accessible" : "container_not_found",
                "The configured container does not exist; the API creates it on first upload.");
        }
        catch (RequestFailedException exception)
        {
            Stage("container", false, exception.ErrorCode switch
            {
                "AuthenticationFailed" or "AuthorizationFailure" or "AuthorizationPermissionMismatch" => "authorization_failed",
                _ => $"container_error_{exception.Status}",
            }, "The configured credentials cannot read the container.");
        }
        catch (Exception)
        {
            Stage("container", false, "network_error", "The blob endpoint could not be reached.");
        }

        return new DiagnosticReport("azurite", stages);
    }
}
