using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Backend.Hosting;

internal static class OpenApiConfiguration
{
    public static void Configure(OpenApiOptions options)
    {
        options.AddDocumentTransformer((document, context, cancellationToken) =>
        {
            document.Info ??= new OpenApiInfo();
            document.Info.Title = "GHE Compliance Dashboard API";
            document.Info.Version = "v1";
            document.Info.Description = "ASP.NET backend API for the GHE Compliance Dashboard. Generated from the application (development only). Most endpoints require a provider-issued RS256 JWT bearer token.";
            return Task.CompletedTask;
        });

        options.AddOperationTransformer((operation, context, cancellationToken) =>
        {
            operation.Responses ??= new OpenApiResponses();
            AddResponse(operation, "400", "Invalid request.");
            AddResponse(operation, "401", "Authentication required or invalid token.");
            AddResponse(operation, "403", "Authenticated but not authorized.");
            AddResponse(operation, "429", "Rate limit exceeded.");
            AddResponse(operation, "500", "Internal server error.");
            return Task.CompletedTask;
        });
    }

    private static void AddResponse(OpenApiOperation operation, string statusCode, string description)
    {
        if (operation.Responses is not null && operation.Responses.ContainsKey(statusCode))
        {
            return;
        }

        operation.Responses ??= new OpenApiResponses();
        operation.Responses[statusCode] = new OpenApiResponse { Description = description };
    }
}