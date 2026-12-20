using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ajp.Remote.Protocol;

public static partial class SignalingEnvelopeValidator
{
    public static SignalingEnvelope DeserializeAndValidate(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.IsEmpty || utf8Json.Length > ProtocolConstants.MaximumEnvelopeBytes)
        {
            throw new ProtocolValidationException("envelope_size", "Envelope size is outside the allowed range.");
        }

        SignalingEnvelope envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<SignalingEnvelope>(utf8Json, ProtocolJson.Options)
                ?? throw new ProtocolValidationException("invalid_envelope", "Envelope cannot be null.");
        }
        catch (JsonException exception)
        {
            throw new ProtocolValidationException("invalid_json", "Envelope is not valid protocol JSON.", exception);
        }

        Validate(envelope);
        return envelope;
    }

    public static void Validate(SignalingEnvelope envelope)
    {
        if (envelope.Version != ProtocolConstants.CurrentVersion)
        {
            throw new ProtocolValidationException("unsupported_version", "Protocol version is not supported.");
        }

        if (envelope.SessionId == Guid.Empty || envelope.MessageId == Guid.Empty)
        {
            throw new ProtocolValidationException("invalid_identifier", "Session and message identifiers must be non-empty UUIDs.");
        }

        if (envelope.Payload.ValueKind != JsonValueKind.Object)
        {
            throw new ProtocolValidationException("invalid_payload", "Payload must be a JSON object.");
        }

        switch (envelope.Type)
        {
            case SignalingMessageType.Presence:
                DeserializePayload<PresencePayload>(envelope.Payload);
                break;
            case SignalingMessageType.Request:
                var request = DeserializePayload<AccessRequestPayload>(envelope.Payload);
                ValidateScope(request.RequestedScope, allowNone: false);
                break;
            case SignalingMessageType.Accept:
                var acceptance = DeserializePayload<AccessDecisionPayload>(envelope.Payload);
                ValidateScope(acceptance.GrantedScope, allowNone: false);
                ValidateReasonCode(acceptance.ReasonCode);
                break;
            case SignalingMessageType.Reject:
                var rejection = DeserializePayload<AccessDecisionPayload>(envelope.Payload);
                if (rejection.GrantedScope != AccessScope.None)
                {
                    throw new ProtocolValidationException("invalid_scope", "A rejection cannot grant access.");
                }
                ValidateReasonCode(rejection.ReasonCode);
                break;
            case SignalingMessageType.Offer:
            case SignalingMessageType.Answer:
                var description = DeserializePayload<SessionDescriptionPayload>(envelope.Payload);
                ValidateLength(description.Sdp, ProtocolConstants.MaximumSessionDescriptionCharacters, "sdp");
                if (!Sha256FingerprintRegex().IsMatch(description.DtlsFingerprintSha256))
                {
                    throw new ProtocolValidationException("invalid_fingerprint", "DTLS fingerprint must be a SHA-256 fingerprint.");
                }
                break;
            case SignalingMessageType.Ice:
                var candidate = DeserializePayload<IceCandidatePayload>(envelope.Payload);
                ValidateLength(candidate.Candidate, ProtocolConstants.MaximumIceCandidateCharacters, "candidate");
                if (candidate.SdpMLineIndex is < 0 or > 255)
                {
                    throw new ProtocolValidationException("invalid_mline", "SDP media line index is outside the allowed range.");
                }
                break;
            case SignalingMessageType.Revoke:
            case SignalingMessageType.End:
                ValidateReasonCode(DeserializePayload<SessionTerminationPayload>(envelope.Payload).ReasonCode);
                break;
            case SignalingMessageType.Heartbeat:
                if (DeserializePayload<HeartbeatPayload>(envelope.Payload).Sequence < 0)
                {
                    throw new ProtocolValidationException("invalid_sequence", "Heartbeat sequence cannot be negative.");
                }
                break;
            case SignalingMessageType.Error:
                var error = DeserializePayload<ErrorPayload>(envelope.Payload);
                ValidateReasonCode(error.Code);
                ValidateLength(error.Message, ProtocolConstants.MaximumErrorMessageCharacters, "message");
                break;
            default:
                throw new ProtocolValidationException("unsupported_type", "Message type is not supported.");
        }
    }

    private static T DeserializePayload<T>(JsonElement payload)
    {
        try
        {
            return payload.Deserialize<T>(ProtocolJson.Options)
                ?? throw new ProtocolValidationException("invalid_payload", "Payload cannot be null.");
        }
        catch (JsonException exception)
        {
            throw new ProtocolValidationException("invalid_payload", "Payload does not match its message type.", exception);
        }
    }

    private static void ValidateScope(AccessScope scope, bool allowNone)
    {
        if (AccessScopeRules.HasUnknownFlags(scope) || (!allowNone && scope == AccessScope.None))
        {
            throw new ProtocolValidationException("invalid_scope", "Access scope is not allowed.");
        }

        if (AccessScopeRules.RequiresMissingViewScreen(scope))
        {
            throw new ProtocolValidationException("invalid_scope", "Every permission requires screen viewing permission.");
        }
    }

    private static void ValidateReasonCode(string? value)
    {
        if (value is not null && !ReasonCodeRegex().IsMatch(value))
        {
            throw new ProtocolValidationException("invalid_reason", "Reason code is invalid.");
        }
    }

    private static void ValidateLength(string? value, int maximum, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum)
        {
            throw new ProtocolValidationException($"invalid_{field}", $"{field} is empty or exceeds its maximum length.");
        }
    }

    [GeneratedRegex("^(?:[0-9A-Fa-f]{2}:){31}[0-9A-Fa-f]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256FingerprintRegex();

    [GeneratedRegex("^[a-z][a-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ReasonCodeRegex();
}

public sealed class ProtocolValidationException : Exception
{
    public ProtocolValidationException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; }
}
