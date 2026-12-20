namespace Ajp.Remote.Protocol;

public static class ProtocolConstants
{
    public const int CurrentVersion = 1;
    public const int MaximumEnvelopeBytes = 64 * 1024;
    public const int MaximumSessionDescriptionCharacters = 48 * 1024;
    public const int MaximumIceCandidateCharacters = 4 * 1024;
    public const int MaximumErrorMessageCharacters = 512;
    public const int PublicDeviceIdLength = 12;
}
