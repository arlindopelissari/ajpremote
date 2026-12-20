using System.Text.Json.Serialization;

namespace Ajp.Remote.Protocol;

[JsonConverter(typeof(JsonStringEnumConverter<SessionState>))]
public enum SessionState
{
    [JsonStringEnumMemberName("requested")]
    Requested,
    [JsonStringEnumMemberName("accepted")]
    Accepted,
    [JsonStringEnumMemberName("negotiating")]
    Negotiating,
    [JsonStringEnumMemberName("connected")]
    Connected,
    [JsonStringEnumMemberName("ended")]
    Ended,
    [JsonStringEnumMemberName("rejected")]
    Rejected,
    [JsonStringEnumMemberName("expired")]
    Expired,
}

[Flags]
[JsonConverter(typeof(AccessScopeJsonConverter))]
public enum AccessScope
{
    [JsonStringEnumMemberName("none")]
    None = 0,
    [JsonStringEnumMemberName("viewScreen")]
    ViewScreen = 1,
    [JsonStringEnumMemberName("controlInput")]
    ControlInput = 2,
    /// <summary>Plain text copied after the session starts, in both directions.</summary>
    [JsonStringEnumMemberName("shareClipboard")]
    ShareClipboard = 4,
}

public sealed record SessionRequest(
    string DeviceId,
    AccessScope RequestedScope);

public sealed record SessionResponse(
    Guid SessionId,
    SessionState State,
    AccessScope RequestedScope,
    DateTimeOffset ExpiresAt);

public sealed record TurnCredentialsResponse(
    IReadOnlyList<string> Urls,
    string Username,
    string Credential,
    DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"{nameof(TurnCredentialsResponse)} {{ UrlCount = {Urls.Count}, ExpiresAt = {ExpiresAt:O} }}";
}

public sealed record DeviceRegistrationRequest(
    string PublicKeySpki,
    string KeyAlgorithm,
    bool PersistIdentity);

public sealed record DeviceRegistrationResponse(
    string DeviceId,
    string AccessToken,
    DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"{nameof(DeviceRegistrationResponse)} {{ DeviceId = {DeviceId}, ExpiresAt = {ExpiresAt:O} }}";
}

public sealed record HealthResponse(string Status, int ProtocolVersion);
