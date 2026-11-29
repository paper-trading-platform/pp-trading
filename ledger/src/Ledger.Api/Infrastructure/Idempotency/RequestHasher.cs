using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ledger.Api.Infrastructure.Idempotency;

/// <summary>
/// The SHA-256 (lower-case hex) of a request body in canonical form: object properties sorted by name at every level, no insignificant
/// whitespace, strings and numbers as they were written. The same content in another property order or layout has the same hash; any change of
/// a value, an added or removed property, the order of an array, or a number instead of a string has another.
/// </summary>
public static class RequestHasher
{
    /// <summary>The operation (`POST /orders`) is part of what is hashed: a key reused on another endpoint with the same body is another request.</summary>
    public static string Hash(string operation, JsonElement body)
    {
        using var buffer = new MemoryStream();
        buffer.Write(Encoding.UTF8.GetBytes(operation));
        buffer.WriteByte(0);
        using var writer = new Utf8JsonWriter(buffer);
        Write(writer, body);
        writer.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => SafeName(p), StringComparer.Ordinal))
                {
                    writer.WritePropertyName(SafeName(property));
                    Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) Write(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                try
                {
                    writer.WriteStringValue(element.GetString());
                }
                catch (InvalidOperationException)
                {
                    writer.WriteStringValue(element.GetRawText()); // a lone surrogate cannot be decoded: its text as written still tells requests apart
                }
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText());
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }

    private static string SafeName(JsonProperty property)
    {
        try
        {
            return property.Name;
        }
        catch (InvalidOperationException)
        {
            return property.Value.ValueKind.ToString() + ":undecodable-name";
        }
    }
}
