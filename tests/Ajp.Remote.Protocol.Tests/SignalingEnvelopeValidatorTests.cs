using System.Text;
using System.Text.Json;
using Ajp.Remote.Protocol;

namespace Ajp.Remote.Protocol.Tests;

[TestClass]
public sealed class SignalingEnvelopeValidatorTests
{
    private static readonly Guid SessionId = Guid.Parse("b4132139-c890-4c57-95ea-282ec6bf50fd");
    private static readonly Guid MessageId = Guid.Parse("31b07516-edf7-4cf1-910d-4627375a26a0");

    [TestMethod]
    public void ValidRequestEnvelopeIsAccepted()
    {
        var json = CreateEnvelopeJson("request", "{\"requestedScope\":[\"viewScreen\",\"controlInput\"]}");

        var envelope = SignalingEnvelopeValidator.DeserializeAndValidate(Encoding.UTF8.GetBytes(json));

        Assert.AreEqual(SignalingMessageType.Request, envelope.Type);
        Assert.AreEqual(SessionId, envelope.SessionId);
    }

    [TestMethod]
    public void OversizedEnvelopeIsRejectedBeforeDeserialization()
    {
        var bytes = new byte[ProtocolConstants.MaximumEnvelopeBytes + 1];

        var exception = Assert.ThrowsExactly<ProtocolValidationException>(() =>
            SignalingEnvelopeValidator.DeserializeAndValidate(bytes));

        Assert.AreEqual("envelope_size", exception.Code);
    }

    [TestMethod]
    public void UnsupportedVersionIsRejected()
    {
        var json = CreateEnvelopeJson("heartbeat", "{\"sequence\":1}", version: 2);

        var exception = Assert.ThrowsExactly<ProtocolValidationException>(() =>
            SignalingEnvelopeValidator.DeserializeAndValidate(Encoding.UTF8.GetBytes(json)));

        Assert.AreEqual("unsupported_version", exception.Code);
    }

    [TestMethod]
    public void ControlWithoutViewIsRejected()
    {
        var json = CreateEnvelopeJson("request", "{\"requestedScope\":[\"controlInput\"]}");

        var exception = Assert.ThrowsExactly<ProtocolValidationException>(() =>
            SignalingEnvelopeValidator.DeserializeAndValidate(Encoding.UTF8.GetBytes(json)));

        Assert.AreEqual("invalid_scope", exception.Code);
    }

    [TestMethod]
    public void UnknownPayloadMemberIsRejected()
    {
        var json = CreateEnvelopeJson("heartbeat", "{\"sequence\":1,\"tenantId\":\"forged\"}");

        var exception = Assert.ThrowsExactly<ProtocolValidationException>(() =>
            SignalingEnvelopeValidator.DeserializeAndValidate(Encoding.UTF8.GetBytes(json)));

        Assert.AreEqual("invalid_payload", exception.Code);
    }

    [TestMethod]
    public void InvalidDtlsFingerprintIsRejected()
    {
        var json = CreateEnvelopeJson(
            "offer",
            "{\"sdp\":\"v=0\",\"dtlsFingerprintSha256\":\"not-a-fingerprint\"}");

        var exception = Assert.ThrowsExactly<ProtocolValidationException>(() =>
            SignalingEnvelopeValidator.DeserializeAndValidate(Encoding.UTF8.GetBytes(json)));

        Assert.AreEqual("invalid_fingerprint", exception.Code);
    }

    [TestMethod]
    public void EmptyMessageIdentifierIsRejected()
    {
        var json = $$$"""
            {"version":1,"type":"heartbeat","sessionId":"{{{SessionId}}}","messageId":"{{{Guid.Empty}}}","payload":{"sequence":1}}
            """;

        var exception = Assert.ThrowsExactly<ProtocolValidationException>(() =>
            SignalingEnvelopeValidator.DeserializeAndValidate(Encoding.UTF8.GetBytes(json)));

        Assert.AreEqual("invalid_identifier", exception.Code);
    }

    [TestMethod]
    public void AccessScopeIntegerEncodingIsRejected()
    {
        var json = CreateEnvelopeJson("request", "{\"requestedScope\":3}");

        var exception = Assert.ThrowsExactly<ProtocolValidationException>(() =>
            SignalingEnvelopeValidator.DeserializeAndValidate(Encoding.UTF8.GetBytes(json)));

        Assert.AreEqual("invalid_payload", exception.Code);
    }

    [TestMethod]
    public void TurnCredentialsToStringDoesNotExposeCredential()
    {
        var response = new TurnCredentialsResponse(
            ["turn:turn.example.test:3478"],
            "temporary-user",
            "super-secret-value",
            new DateTimeOffset(2026, 1, 1, 12, 5, 0, TimeSpan.Zero));

        var text = response.ToString();

        Assert.DoesNotContain("super-secret-value", text, StringComparison.Ordinal);
        Assert.DoesNotContain("temporary-user", text, StringComparison.Ordinal);
    }

    [TestMethod]
    public void DeviceRegistrationToStringDoesNotExposeAccessToken()
    {
        var response = new DeviceRegistrationResponse(
            "123456789012",
            "secret-access-token",
            new DateTimeOffset(2026, 1, 1, 12, 5, 0, TimeSpan.Zero));

        Assert.DoesNotContain("secret-access-token", response.ToString(), StringComparison.Ordinal);
    }

    private static string CreateEnvelopeJson(string type, string payload, int version = 1) => $$$"""
        {"version":{{{version}}},"type":"{{{type}}}","sessionId":"{{{SessionId}}}","messageId":"{{{MessageId}}}","payload":{{{payload}}}}
        """;
}
