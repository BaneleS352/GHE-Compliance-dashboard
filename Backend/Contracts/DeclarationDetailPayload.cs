using System.Text.Json;
using System.Text.Json.Nodes;

namespace Backend.Contracts;

/// <summary>
/// Builds the declaration detail payload. Node returns
/// <c>{ ...declarationResponse(declaration), workflowSteps }</c> at the top
/// level (no wrapper object), and the SPA maps those top-level fields.
/// </summary>
public static class DeclarationDetailPayload
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static JsonObject Build(DeclarationDetailResponse detail)
    {
        var payload = JsonNode.Parse(JsonSerializer.Serialize(detail.Declaration, Options))!.AsObject();
        payload["workflowSteps"] = JsonNode.Parse(JsonSerializer.Serialize(detail.WorkflowSteps, Options));
        return payload;
    }
}
