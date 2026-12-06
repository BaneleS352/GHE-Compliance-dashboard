using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Backend.Contracts;

/// <summary>
/// Binds a DTO string field from the Node `numericId` union shape — a JSON
/// integer or a numeric string — which is exactly what the SPA sends and what
/// the Node zod schema accepted
/// (<c>z.union([z.number().int(), z.string().regex(/^\d+$/)])</c>). Numbers
/// are rendered as invariant-culture strings so the existing string parsing
/// and validation downstream is unchanged. Any other token fails binding and
/// surfaces as the same 400 <c>{"error":"Invalid request"}</c> body Node
/// returned for schema failures.
/// </summary>
public sealed class NumericIdStringJsonConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number when reader.TryGetInt64(out var id) => id.ToString(CultureInfo.InvariantCulture),
            JsonTokenType.Number => reader.GetDecimal().ToString(CultureInfo.InvariantCulture),
            _ => throw new JsonException("Expected a numeric identifier"),
        };
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }
}
