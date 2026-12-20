using Ajp.Remote.Protocol;

namespace Ajp.Remote.Transport.Wan;

/// <summary>Public 12-digit address of a PC on the internet. It is never a credential.</summary>
public static class RemoteId
{
    public static bool IsValid(string? value) =>
        value is { Length: ProtocolConstants.PublicDeviceIdLength } && value[0] != '0' && value.All(char.IsAsciiDigit);

    /// <summary>Accepts the digits with the spaces people type or paste.</summary>
    public static bool TryParse(string? text, out string id)
    {
        id = text is { Length: <= 64 } ? string.Concat(text.Where(character => !char.IsWhiteSpace(character))) : string.Empty;
        return IsValid(id);
    }

    public static string Format(string id) => IsValid(id) ? $"{id[..3]} {id[3..6]} {id[6..9]} {id[9..]}" : id;
}
