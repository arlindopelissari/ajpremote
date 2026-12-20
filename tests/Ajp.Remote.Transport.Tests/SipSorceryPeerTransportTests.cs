using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Ajp.Remote.Transport;
using Ajp.Remote.Transport.WebRtc;

namespace Ajp.Remote.Transport.Tests;

[TestClass]
public sealed partial class SipSorceryPeerTransportTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [TestMethod]
    [Timeout(60_000)]
    public async Task OfflineLanPeersConnectWithVerifiedFingerprintsAndExchangeBothChannels()
    {
        await using var pair = await ConnectedPair.CreateAsync();

        Assert.AreEqual(PeerTransportState.Connected, pair.Operator.State);
        Assert.AreEqual(PeerTransportState.Connected, pair.Client.State);
        Assert.AreEqual(pair.Client.LocalDtlsFingerprintSha256, pair.Operator.NegotiatedRemoteDtlsFingerprintSha256);
        Assert.AreEqual(pair.Operator.LocalDtlsFingerprintSha256, pair.Client.NegotiatedRemoteDtlsFingerprintSha256);
        Assert.IsFalse(pair.GatheredCandidates.IsEmpty);
        var policy = new IceCandidatePolicy();
        Assert.IsTrue(pair.GatheredCandidates.All(policy.IsAllowedForLan), "Candidato fora da política LAN foi emitido.");

        await pair.Operator.SendAsync(PeerChannel.Control, Encoding.UTF8.GetBytes("key-down"), CancellationToken.None);
        await pair.Operator.SendAsync(PeerChannel.PointerMotion, Encoding.UTF8.GetBytes("move"), CancellationToken.None);
        await pair.Client.SendAsync(PeerChannel.Control, Encoding.UTF8.GetBytes("ack"), CancellationToken.None);

        using var timeout = new CancellationTokenSource(Wait);
        Assert.AreEqual("key-down", Encoding.UTF8.GetString((await pair.Client.ControlMessages.ReadAsync(timeout.Token)).Span));
        Assert.AreEqual("move", Encoding.UTF8.GetString((await pair.Client.PointerMessages.ReadAsync(timeout.Token)).Span));
        Assert.AreEqual("ack", Encoding.UTF8.GetString((await pair.Operator.ControlMessages.ReadAsync(timeout.Token)).Span));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task StoppingOnePeerEndsTheOtherAndCompletesItsQueues()
    {
        await using var pair = await ConnectedPair.CreateAsync();

        await pair.Operator.StopAsync(CancellationToken.None);

        Assert.AreEqual(PeerTransportState.Stopped, pair.Operator.State);
        await ConnectedPair.WaitForStateAsync(pair.Client, PeerTransportState.Faulted);
        using var timeout = new CancellationTokenSource(Wait);
        await pair.Client.ControlMessages.Completion.WaitAsync(timeout.Token);
        await Assert.ThrowsExactlyAsync<PeerTransportException>(async () =>
            await pair.Client.SendAsync(PeerChannel.Control, new byte[] { 1 }, CancellationToken.None));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OversizedMessageIsRejectedBeforeSending()
    {
        await using var pair = await ConnectedPair.CreateAsync();

        var exception = await Assert.ThrowsExactlyAsync<PeerTransportException>(async () =>
            await pair.Operator.SendAsync(
                PeerChannel.Control,
                new byte[PeerTransportOptions.DefaultMaximumMessageBytes + 1],
                CancellationToken.None));
        Assert.AreEqual("message_too_large", exception.Code);
    }

    [TestMethod]
    public async Task RemoteDescriptionWhoseSdpFingerprintDiffersFromSignalingIsRejected()
    {
        await using var offerer = new SipSorceryPeerTransport();
        await using var answerer = new SipSorceryPeerTransport();
        await offerer.StartAsync(PeerTransportOptions.ForOfflineLan("s1"), CancellationToken.None);
        await answerer.StartAsync(PeerTransportOptions.ForOfflineLan("s1"), CancellationToken.None);
        var offer = await offerer.CreateOfferAsync(CancellationToken.None);
        var forged = offer with { DtlsFingerprintSha256 = string.Join(':', Enumerable.Repeat("AB", 32)) };

        var exception = await Assert.ThrowsExactlyAsync<PeerTransportException>(async () =>
            await answerer.ApplyRemoteDescriptionAsync(forged, CancellationToken.None));
        Assert.AreEqual("fingerprint_mismatch", exception.Code);
    }

    [TestMethod]
    public async Task SdpWithoutFingerprintIsRejected()
    {
        await using var offerer = new SipSorceryPeerTransport();
        await using var answerer = new SipSorceryPeerTransport();
        await offerer.StartAsync(PeerTransportOptions.ForOfflineLan("s1"), CancellationToken.None);
        await answerer.StartAsync(PeerTransportOptions.ForOfflineLan("s1"), CancellationToken.None);
        var offer = await offerer.CreateOfferAsync(CancellationToken.None);
        var stripped = offer with { Sdp = FingerprintLine().Replace(offer.Sdp, string.Empty) };

        var exception = await Assert.ThrowsExactlyAsync<PeerTransportException>(async () =>
            await answerer.ApplyRemoteDescriptionAsync(stripped, CancellationToken.None));
        Assert.AreEqual("missing_fingerprint", exception.Code);
    }

    [TestMethod]
    public async Task AnswerCannotBeCreatedWithoutRemoteOfferAndOffererRejectsRemoteOffer()
    {
        await using var offerer = new SipSorceryPeerTransport();
        await using var other = new SipSorceryPeerTransport();
        await offerer.StartAsync(PeerTransportOptions.ForOfflineLan("s1"), CancellationToken.None);
        await other.StartAsync(PeerTransportOptions.ForOfflineLan("s1"), CancellationToken.None);
        var offer = await offerer.CreateOfferAsync(CancellationToken.None);

        await Assert.ThrowsExactlyAsync<PeerTransportException>(async () =>
            await other.CreateAnswerAsync(CancellationToken.None));
        await Assert.ThrowsExactlyAsync<PeerTransportException>(async () =>
            await offerer.ApplyRemoteDescriptionAsync(offer, CancellationToken.None));
    }

    [TestMethod]
    public async Task SendBeforeConnectedIsRejected()
    {
        await using var transport = new SipSorceryPeerTransport();
        await transport.StartAsync(PeerTransportOptions.ForOfflineLan("s1"), CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<PeerTransportException>(async () =>
            await transport.SendAsync(PeerChannel.Control, new byte[] { 1 }, CancellationToken.None));
        Assert.AreEqual("not_connected", exception.Code);
    }

    [TestMethod]
    public async Task LanModeRejectsRemoteCandidatesOutsidePolicy()
    {
        await using var transport = new SipSorceryPeerTransport();
        await transport.StartAsync(PeerTransportOptions.ForOfflineLan("s1"), CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<PeerTransportException>(async () =>
            await transport.AddRemoteIceCandidateAsync(
                new IceCandidate("candidate:1 1 udp 1686052607 203.0.113.10 50000 typ srflx raddr 0.0.0.0 rport 0", "0", 0),
                CancellationToken.None));
        Assert.AreEqual("candidate_rejected", exception.Code);
    }

    [TestMethod]
    public void LanOptionsRejectIceServers()
    {
        var options = new PeerTransportOptions(
            "s1",
            IsLanOnly: true,
            [new IceServer([new Uri("stun:stun.example.com:3478")], null, null)]);

        Assert.ThrowsExactly<ArgumentException>(options.Validate);
    }

    [TestMethod]
    [DataRow("candidate:1 1 udp 2130706431 192.168.0.20 50000 typ host", true)]
    [DataRow("a=candidate:1 1 UDP 2130706431 10.1.2.3 50000 typ host generation 0", true)]
    [DataRow("candidate:1 1 udp 2130706431 fd00::1 50000 typ host", true)]
    [DataRow("candidate:1 1 udp 2130706431 8.8.8.8 50000 typ host", false)]
    [DataRow("candidate:1 1 udp 2130706431 2001:db8::1 50000 typ host", false)]
    [DataRow("candidate:1 1 udp 2130706431 0b4d3c2a-1111-2222-3333-444455556666.local 50000 typ host", false)]
    [DataRow("candidate:1 1 udp 1686052607 192.168.0.20 50000 typ srflx raddr 0.0.0.0 rport 0", false)]
    [DataRow("candidate:1 1 udp 41885439 192.168.0.20 50000 typ relay raddr 0.0.0.0 rport 0", false)]
    [DataRow("candidate:1 1 tcp 2130706431 192.168.0.20 9 typ host tcptype active", false)]
    [DataRow("candidate:1 1 udp 2130706431 192.168.0.20 0 typ host", false)]
    [DataRow("garbage", false)]
    [DataRow("", false)]
    public void LanCandidatePolicy(string candidate, bool allowed)
    {
        Assert.AreEqual(allowed, new IceCandidatePolicy().IsAllowedForLan(candidate));
    }

    [TestMethod]
    public void RemoteSdpCandidateLinesOutsidePolicyAreRemoved()
    {
        var transport = new SipSorceryPeerTransport();
        var sdp = "v=0\r\na=candidate:1 1 udp 1 192.168.0.20 50000 typ host\r\na=candidate:2 1 udp 1 8.8.8.8 50000 typ host\r\na=end-of-candidates";

        var filtered = transport.RemoveDisallowedCandidateLines(sdp);

        Assert.Contains("192.168.0.20", filtered);
        Assert.DoesNotContain("8.8.8.8", filtered);
        Assert.Contains("a=end-of-candidates", filtered);
    }

    [GeneratedRegex(@"a=fingerprint:[^\r\n]*\r\n")]
    private static partial Regex FingerprintLine();

    /// <summary>Two transports wired by an in-memory relay standing in for authenticated LAN signaling.</summary>
    private sealed class ConnectedPair : IAsyncDisposable
    {
        private ConnectedPair()
        {
        }

        public SipSorceryPeerTransport Operator { get; } = new();

        public SipSorceryPeerTransport Client { get; } = new();

        public ConcurrentBag<string> GatheredCandidates { get; } = [];

        public static async Task<ConnectedPair> CreateAsync(bool offersH264Screen = false)
        {
            var pair = new ConnectedPair();
            var operatorConnected = ConnectedPair.WaitForStateAsync(pair.Operator, PeerTransportState.Connected);
            var clientConnected = ConnectedPair.WaitForStateAsync(pair.Client, PeerTransportState.Connected);
            pair.Relay(pair.Operator, pair.Client);
            pair.Relay(pair.Client, pair.Operator);

            await pair.Operator.StartAsync(PeerTransportOptions.ForOfflineLan("s1") with { OffersH264Screen = offersH264Screen }, CancellationToken.None);
            await pair.Client.StartAsync(PeerTransportOptions.ForOfflineLan("s1"), CancellationToken.None);
            var offer = await pair.Operator.CreateOfferAsync(CancellationToken.None);
            await pair.Client.ApplyRemoteDescriptionAsync(offer, CancellationToken.None);
            var answer = await pair.Client.CreateAnswerAsync(CancellationToken.None);
            await pair.Operator.ApplyRemoteDescriptionAsync(answer, CancellationToken.None);

            await Task.WhenAll(operatorConnected, clientConnected);
            return pair;
        }

        public static Task WaitForStateAsync(SipSorceryPeerTransport transport, PeerTransportState expected)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transport.StateChanged += (_, state) =>
            {
                if (state == expected)
                {
                    done.TrySetResult();
                }
                else if (state is PeerTransportState.Faulted or PeerTransportState.Stopped)
                {
                    done.TrySetException(new AssertFailedException($"Estado {state} ({transport.FaultCode}) em vez de {expected}."));
                }
            };

            if (transport.State == expected)
            {
                done.TrySetResult();
            }

            return done.Task.WaitAsync(Wait);
        }

        public async ValueTask DisposeAsync()
        {
            await Operator.DisposeAsync();
            await Client.DisposeAsync();
        }

        private void Relay(SipSorceryPeerTransport from, SipSorceryPeerTransport to)
        {
            from.LocalIceCandidateGathered += (_, candidate) =>
            {
                GatheredCandidates.Add(candidate.Candidate);
                _ = to.AddRemoteIceCandidateAsync(candidate, CancellationToken.None).AsTask();
            };
        }
    }
}
