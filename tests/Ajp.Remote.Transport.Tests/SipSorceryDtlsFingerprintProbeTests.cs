using System.Text.RegularExpressions;
using SIPSorcery.Net;

namespace Ajp.Remote.Transport.Tests;

/// <summary>
/// Evidence for ADR 0001 gate 7: does SIPSorcery itself reject a DTLS certificate that does not
/// match the fingerprint in the remote SDP? The answer decides whether our own check is mandatory.
/// </summary>
[TestClass]
public sealed partial class SipSorceryDtlsFingerprintProbeTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task LibraryRejectsDtlsCertificateThatDoesNotMatchSdpFingerprint()
    {
        var result = await RunAsync(tamperOfferFingerprint: true);
        Console.WriteLine($"tampered: operator={result.Operator} client={result.Client}");
        Assert.AreNotEqual(RTCPeerConnectionState.connected, result.Client);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task UntamperedPeersConnect()
    {
        var result = await RunAsync(tamperOfferFingerprint: false);
        Assert.AreEqual(RTCPeerConnectionState.connected, result.Client);
        Assert.AreEqual(RTCPeerConnectionState.connected, result.Operator);
    }

    private static async Task<(RTCPeerConnectionState Operator, RTCPeerConnectionState Client)> RunAsync(bool tamperOfferFingerprint)
    {
        var configuration = new RTCConfiguration { iceServers = [] };
        using var operatorPeer = new RTCPeerConnection(configuration);
        using var clientPeer = new RTCPeerConnection(configuration);
        var operatorDone = Terminal(operatorPeer);
        var clientDone = Terminal(clientPeer);
        operatorPeer.onicecandidate += candidate => clientPeer.addIceCandidate(ToInit(candidate));
        clientPeer.onicecandidate += candidate => operatorPeer.addIceCandidate(ToInit(candidate));
        await operatorPeer.createDataChannel("control", new RTCDataChannelInit { ordered = true });

        var offer = operatorPeer.createOffer(null);
        await operatorPeer.setLocalDescription(offer);
        var deliveredOffer = offer;
        if (tamperOfferFingerprint)
        {
            deliveredOffer = new RTCSessionDescriptionInit
            {
                type = offer.type,
                sdp = FingerprintLine().Replace(offer.sdp, "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("AB", 32))),
            };
            Assert.AreNotEqual(offer.sdp, deliveredOffer.sdp, "A fingerprint do SDP não foi encontrada para adulteração.");
        }

        Assert.AreEqual(SetDescriptionResultEnum.OK, clientPeer.setRemoteDescription(deliveredOffer));
        var answer = clientPeer.createAnswer(null);
        await clientPeer.setLocalDescription(answer);
        Assert.AreEqual(SetDescriptionResultEnum.OK, operatorPeer.setRemoteDescription(answer));

        await Task.WhenAll(operatorDone, clientDone).WaitAsync(TimeSpan.FromSeconds(20)).ContinueWith(_ => { }, TaskScheduler.Default);
        return (operatorPeer.connectionState, clientPeer.connectionState);
    }

    private static Task Terminal(RTCPeerConnection peer)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.onconnectionstatechange += state =>
        {
            if (state is RTCPeerConnectionState.connected or RTCPeerConnectionState.failed or RTCPeerConnectionState.closed)
            {
                done.TrySetResult();
            }
        };
        return done.Task;
    }

    private static RTCIceCandidateInit ToInit(RTCIceCandidate candidate) => new()
    {
        candidate = candidate.candidate,
        sdpMid = candidate.sdpMid,
        sdpMLineIndex = candidate.sdpMLineIndex,
        usernameFragment = candidate.usernameFragment,
    };

    [GeneratedRegex(@"a=fingerprint:sha-256 [0-9A-Fa-f:]+")]
    private static partial Regex FingerprintLine();
}
