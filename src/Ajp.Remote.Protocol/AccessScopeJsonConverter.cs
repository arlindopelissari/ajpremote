using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ajp.Remote.Protocol;

public sealed class AccessScopeJsonConverter : JsonConverter<AccessScope>
{
    public override AccessScope Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Access scope must be an array.");
        }

        var result = AccessScope.None;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException("Access scope entries must be strings.");
            }

            result |= reader.GetString() switch
            {
                "viewScreen" => AccessScope.ViewScreen,
                "controlInput" => AccessScope.ControlInput,
                "shareClipboard" => AccessScope.ShareClipboard,
                _ => throw new JsonException("Access scope entry is not supported."),
            };
        }

        if (reader.TokenType != JsonTokenType.EndArray)
        {
            throw new JsonException("Access scope array is incomplete.");
        }

        return result;
    }

    public override void Write(Utf8JsonWriter writer, AccessScope value, JsonSerializerOptions options)
    {
        if (AccessScopeRules.HasUnknownFlags(value))
        {
            throw new JsonException("Access scope contains unsupported flags.");
        }

        writer.WriteStartArray();
        if (value.HasFlag(AccessScope.ViewScreen))
        {
            writer.WriteStringValue("viewScreen");
        }
        if (value.HasFlag(AccessScope.ControlInput))
        {
            writer.WriteStringValue("controlInput");
        }
        if (value.HasFlag(AccessScope.ShareClipboard))
        {
            writer.WriteStringValue("shareClipboard");
        }
        writer.WriteEndArray();
    }
}
