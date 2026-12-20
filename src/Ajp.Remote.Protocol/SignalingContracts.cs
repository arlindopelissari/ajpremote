using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ajp.Remote.Protocol;

[JsonConverter(typeof(JsonStringEnumConverter<SignalingMessageType>))]
public enum SignalingMessageType
{
    [JsonStringEnumMemberName("presence")]
    Presence,
    [JsonStringEnumMemberName("request")]
    Request,
    [JsonStringEnumMemberName("accept")]
    Accept,
    [JsonStringEnumMemberName("reject")]
    Reject,
    [JsonStringEnumMemberName("offer")]
    Offer,
    [JsonStringEnumMemberName("answer")]
    Answer,
    [JsonStringEnumMemberName("ice")]
    Ice,
    [JsonStringEnumMemberName("revoke")]
    Revoke,
    [JsonStringEnumMemberName("end")]
    End,
    [JsonStringEnumMemberName("heartbeat")]
    Heartbeat,
    [JsonStringEnumMemberName("error")]
    Error,
}

public sealed record SignalingEnvelope(
    int Version,
    SignalingMessageType Type,
    Guid SessionId,
    Guid MessageId,
    JsonElement Payload);

public sealed record PresencePayload(bool Online);

public sealed record AccessRequestPayload(AccessScope RequestedScope);

public sealed record AccessDecisionPayload(AccessScope GrantedScope, string? ReasonCode = null);

public sealed record SessionDescriptionPayload(string Sdp, string DtlsFingerprintSha256);

public sealed record IceCandidatePayload(string Candidate, string? SdpMid, int? SdpMLineIndex);

public sealed record SessionTerminationPayload(string ReasonCode);

public sealed record HeartbeatPayload(long Sequence);

public sealed record ErrorPayload(string Code, string Message, bool Retryable);
