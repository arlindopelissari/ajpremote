using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;
using Ajp.Remote.Transport.Lan;
using Ajp.Remote.Transport.WebRtc;

namespace Ajp.Remote.Core.Tests;

/// <summary>End-to-end LAN session over real mutual TLS, pairing, signaling and WebRTC on loopback.</summary>
[TestClass]
public sealed partial class LanSessionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private static readonly AccessScope ViewAndControl = AccessScope.ViewScreen | AccessScope.ControlInput;

    [TestMethod]
    [Timeout(60_000)]
    public async Task AcceptedControlSessionConnectsAndDeliversAuthorizedInput()
    {
        await using var harness = await LanHarness.CreateAsync(new ScriptedConsent(ConsentDecision.Accept(ViewAndControl, TimeSpan.FromMinutes(5))));
        harness.Start(ViewAndControl);

        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Connected);
        await harness.WaitClientStateAsync(SessionState.Connected);
        Assert.IsTrue(harness.Machine.CanCapture);
        Assert.IsTrue(harness.Machine.CanControl);
        Assert.AreEqual(ViewAndControl, harness.Operator.GrantedScope);
        Assert.AreEqual(harness.Operator.SessionId, harness.Machine.Snapshot.SessionId);
        Assert.AreEqual("operator-1", harness.Machine.Snapshot.Technician!.SubjectId);

        await harness.Operator.SendInputAsync(PeerChannel.Control, Encoding.UTF8.GetBytes("key"), CancellationToken.None);
        using var timeout = new CancellationTokenSource(Wait);
        await using var input = harness.Client.ReadAuthorizedInputAsync(PeerChannel.Control, timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.IsTrue(await input.MoveNextAsync());
        Assert.AreEqual("key", Encoding.UTF8.GetString(input.Current.Span));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ViewOnlyConsentBlocksOperatorInputAndClientDropsForcedInput()
    {
        await using var harness = await LanHarness.CreateAsync(new ScriptedConsent(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(5))));
        harness.Start(ViewAndControl);
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Connected);
        await harness.WaitClientStateAsync(SessionState.Connected);

        Assert.IsTrue(harness.Machine.CanCapture);
        Assert.IsFalse(harness.Machine.CanControl);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () =>
            await harness.Operator.SendInputAsync(PeerChannel.Control, new byte[] { 1 }, CancellationToken.None));

        // A modified technician app bypassing its own check: the client must still drop the input.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var reading = Task.Run(async () =>
        {
            var delivered = 0;
            try
            {
                await foreach (var _ in harness.Client.ReadAuthorizedInputAsync(PeerChannel.Control, timeout.Token))
                {
                    delivered++;
                }
            }
            catch (OperationCanceledException)
            {
            }

            return delivered;
        });
        await harness.Operator.Transport!.SendAsync(PeerChannel.Control, new byte[] { 1 }, CancellationToken.None);
        await harness.WaitUntilAsync(() => harness.Client.DroppedUnauthorizedMessages == 1);

        Assert.AreEqual(0, await reading);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task FailingConsentPromptRefusesAtOnce()
    {
        await using var harness = await LanHarness.CreateAsync(new FailingConsent());
        harness.Start(AccessScope.ViewScreen | AccessScope.ControlInput);

        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Rejected);
        await harness.Client.Completion.WaitAsync(Wait);
        Assert.AreEqual(SessionState.Rejected, harness.Machine.Snapshot.State);
        Assert.AreEqual(0, harness.ClientTransportsCreated);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RejectedConsentNeverStartsClientTransport()
    {
        await using var harness = await LanHarness.CreateAsync(new ScriptedConsent(ConsentDecision.Reject()));
        harness.Start(AccessScope.ViewScreen);

        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Rejected);
        await harness.Client.Completion.WaitAsync(Wait);
        Assert.AreEqual(SessionState.Rejected, harness.Machine.Snapshot.State);
        Assert.AreEqual(0, harness.ClientTransportsCreated);
        Assert.AreEqual(0, harness.OperatorTransportsCreated);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ClientRevocationEndsBothSidesAndCancelsAuthorization()
    {
        await using var harness = await LanHarness.CreateAsync(new ScriptedConsent(ConsentDecision.Accept(ViewAndControl, TimeSpan.FromMinutes(5))));
        harness.Start(ViewAndControl);
        await harness.WaitClientStateAsync(SessionState.Connected);
        var authorization = harness.Machine.GetAuthorization(AccessScope.ViewScreen);

        harness.Machine.Revoke();

        Assert.IsTrue(authorization.Ended.IsCancellationRequested);
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Ended);
        await harness.Client.Completion.WaitAsync(Wait);
        Assert.AreEqual("consent_revoked", harness.Client.TerminationReason);
        Assert.AreEqual("client_ended", harness.Operator.TerminationReason);
        Assert.AreEqual(PeerTransportState.Stopped, harness.Client.Transport!.State);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EndButtonOnClientEndsSessionImmediately()
    {
        await using var harness = await LanHarness.CreateAsync(new ScriptedConsent(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(5))));
        harness.Start(AccessScope.ViewScreen);
        await harness.WaitClientStateAsync(SessionState.Connected);

        await harness.Client.EndByUserAsync();

        Assert.AreEqual(SessionState.Ended, harness.Machine.Snapshot.State);
        Assert.IsFalse(harness.Machine.CanCapture);
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Ended);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConsentExpiryEndsBothSides()
    {
        await using var harness = await LanHarness.CreateAsync(new ScriptedConsent(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromSeconds(3))));
        harness.Start(AccessScope.ViewScreen);
        await harness.WaitClientStateAsync(SessionState.Connected);

        await harness.WaitClientStateAsync(SessionState.Expired);
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Ended);
        Assert.AreEqual("consent_expired", harness.Client.TerminationReason);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OperatorEndTerminatesClient()
    {
        await using var harness = await LanHarness.CreateAsync(new ScriptedConsent(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(5))));
        harness.Start(AccessScope.ViewScreen);
        await harness.WaitClientStateAsync(SessionState.Connected);

        await harness.Operator.EndAsync();

        await harness.Client.Completion.WaitAsync(Wait);
        Assert.AreEqual(SessionState.Ended, harness.Machine.Snapshot.State);
        Assert.AreEqual("operator_ended", harness.Client.TerminationReason);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OfferBeforeConsentIsAProtocolViolation()
    {
        var consent = new PendingConsent();
        await using var harness = await LanHarness.CreateAsync(consent, startOperatorSession: false);
        await using var rawChannel = LanSignalingChannel.CreateAfterPairing(harness.OperatorConnection, harness.VerifiedClient, Guid.NewGuid());
        var clientRun = harness.Client.RunAsync(CancellationToken.None);

        await rawChannel.SendAsync(Envelope(rawChannel.SessionId, SignalingMessageType.Request, new AccessRequestPayload(AccessScope.ViewScreen)), CancellationToken.None);
        await consent.Asked.WaitAsync(Wait);
        await rawChannel.SendAsync(
            Envelope(rawChannel.SessionId, SignalingMessageType.Offer, new SessionDescriptionPayload("v=0", string.Join(':', Enumerable.Repeat("AB", 32)))),
            CancellationToken.None);

        await clientRun.WaitAsync(Wait);
        Assert.AreEqual("unexpected_message", harness.Client.TerminationReason);
        Assert.AreEqual(SessionState.Ended, harness.Machine.Snapshot.State);
        Assert.AreEqual(0, harness.ClientTransportsCreated);
        await consent.Cancelled.WaitAsync(Wait); // O diálogo de consentimento deve ser cancelado.
        using var timeout = new CancellationTokenSource(Wait);
        var notification = await rawChannel.ReceiveAsync(timeout.Token);
        Assert.AreEqual(SignalingMessageType.Error, notification.Type);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AcceptWithScopeLargerThanRequestedIsRejectedByOperator()
    {
        await using var harness = await LanHarness.CreateAsync(new PendingConsent(), startClientSession: false);
        await using var rawChannel = LanSignalingChannel.CreateForIncomingSession(harness.ClientConnection, harness.VerifiedOperator);
        var operatorRun = harness.Operator.RunAsync(AccessScope.ViewScreen, CancellationToken.None);

        using var timeout = new CancellationTokenSource(Wait);
        var request = await rawChannel.ReceiveAsync(timeout.Token);
        Assert.AreEqual(SignalingMessageType.Request, request.Type);
        await rawChannel.SendAsync(Envelope(rawChannel.SessionId, SignalingMessageType.Accept, new AccessDecisionPayload(ViewAndControl)), CancellationToken.None);

        await operatorRun.WaitAsync(Wait);
        Assert.AreEqual("invalid_scope", harness.Operator.TerminationReason);
        Assert.AreEqual(AccessScope.None, harness.Operator.GrantedScope);
        Assert.AreEqual(0, harness.OperatorTransportsCreated);
    }

    private static SignalingEnvelope Envelope<T>(Guid sessionId, SignalingMessageType type, T payload) =>
        new(ProtocolConstants.CurrentVersion, type, sessionId, Guid.NewGuid(), JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));

    private sealed class FailingConsent : IConsentPrompt
    {
        public ValueTask<ConsentDecision> RequestConsentAsync(ConsentRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A janela de consentimento não pôde ser criada.");
    }

    private sealed class ScriptedConsent(ConsentDecision decision) : IConsentPrompt
    {
        public ValueTask<ConsentDecision> RequestConsentAsync(ConsentRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(decision);
    }

    private sealed class PendingConsent : IConsentPrompt
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Asked => _asked.Task;

        public Task Cancelled => _cancelled.Task;

        public async ValueTask<ConsentDecision> RequestConsentAsync(ConsentRequest request, CancellationToken cancellationToken)
        {
            _asked.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                _cancelled.TrySetResult();
            }

            return ConsentDecision.Reject();
        }
    }

    private sealed class LanHarness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _listenerCancellation = new();
        private readonly TaskCompletionSource _releaseServer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private LanLocalIdentity _clientIdentity = null!;
        private LanLocalIdentity _operatorIdentity = null!;
        private Task _listenerTask = Task.CompletedTask;
        private int _clientTransports;
        private int _operatorTransports;

        public SessionStateMachine Machine { get; } = new();

        public LanClientSession Client { get; private set; } = null!;

        public LanOperatorSession Operator { get; private set; } = null!;

        public LanAuthenticatedConnection OperatorConnection { get; private set; } = null!;

        public LanAuthenticatedConnection ClientConnection { get; private set; } = null!;

        public VerifiedLanPeerIdentity VerifiedClient { get; private set; } = null!;

        public VerifiedLanPeerIdentity VerifiedOperator { get; private set; } = null!;

        public int ClientTransportsCreated => Volatile.Read(ref _clientTransports);

        public int OperatorTransportsCreated => Volatile.Read(ref _operatorTransports);

        public static async Task<LanHarness> CreateAsync(IConsentPrompt consent, bool startOperatorSession = true, bool startClientSession = true, IScreenFrameSource? screenSource = null, bool offersH264Screen = false)
        {
            var harness = new LanHarness();
            await harness.PairAsync();
            if (startClientSession)
            {
                harness.Client = new LanClientSession(
                    harness.ClientConnection,
                    harness.VerifiedOperator,
                    harness.Machine,
                    consent,
                    () =>
                    {
                        Interlocked.Increment(ref harness._clientTransports);
                        return new SipSorceryPeerTransport();
                    },
                    screenSource: screenSource,
                    screenOptions: new ScreenStreamOptions { FrameInterval = TimeSpan.FromMilliseconds(20) });
            }

            if (startOperatorSession)
            {
                harness.Operator = new LanOperatorSession(
                    harness.OperatorConnection,
                    harness.VerifiedClient,
                    () =>
                    {
                        Interlocked.Increment(ref harness._operatorTransports);
                        return new SipSorceryPeerTransport();
                    },
                    offersH264Screen: offersH264Screen);
            }

            return harness;
        }

        public void Start(AccessScope requested)
        {
            _ = Client.RunAsync(CancellationToken.None);
            _ = Operator.RunAsync(requested, CancellationToken.None);
        }

        public Task WaitOperatorStateAsync(LanOperatorSessionState expected) =>
            WaitUntilAsync(() => Operator.State == expected);

        public Task WaitClientStateAsync(SessionState expected) =>
            WaitUntilAsync(() => Machine.Snapshot.State == expected);

        public async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + Wait;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new AssertFailedException(
                        $"Condição não atingida. Cliente={Machine.Snapshot.State}/{Client?.TerminationReason} Operador={Operator?.State}/{Operator?.TerminationReason}");
                }

                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Operator is not null)
            {
                await Operator.DisposeAsync();
            }

            if (Client is not null)
            {
                await Client.DisposeAsync();
            }

            await OperatorConnection.DisposeAsync();
            _releaseServer.TrySetResult();
            await _listenerCancellation.CancelAsync();
            await _listenerTask.WaitAsync(TimeSpan.FromSeconds(5));
            _listenerCancellation.Dispose();
            Machine.Dispose();
            _clientIdentity.Dispose();
            _operatorIdentity.Dispose();
        }

        private async Task PairAsync()
        {
            _clientIdentity = LanLocalIdentity.CreateTemporary("client-loopback");
            _operatorIdentity = LanLocalIdentity.CreateTemporary("operator-loopback");
            var pins = new ProcessCertificatePinAuthorizer();
            pins.AuthorizeOnce(LanPeerRole.Operator, _operatorIdentity.Fingerprint);
            var port = ReserveLoopbackPort();
            var listener = new LanTlsListener(
                new LanListenerOptions([IPAddress.Loopback], port, HandshakeTimeout: TimeSpan.FromSeconds(5)),
                _clientIdentity,
                pins);
            var serverSide = new TaskCompletionSource<(LanAuthenticatedConnection, VerifiedLanPeerIdentity)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _listenerTask = listener.RunAsync(
                async (connection, cancellationToken) =>
                {
                    try
                    {
                        var verified = await LanPairingHandshake.AcceptOperatorAsync(
                            connection,
                            new LanIdentityClaim(LanPeerRole.Client, "client-1", "PC-FINANCEIRO", "AJP", _clientIdentity.Fingerprint.ToString()),
                            new AcceptPairing(),
                            cancellationToken);
                        serverSide.TrySetResult((connection, verified));
                        await _releaseServer.Task.WaitAsync(cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        serverSide.TrySetException(exception);
                    }
                },
                _listenerCancellation.Token);

            OperatorConnection = await ConnectWithRetryAsync(port);
            VerifiedClient = await LanPairingHandshake.PairWithClientAsync(
                OperatorConnection,
                new LanIdentityClaim(LanPeerRole.Operator, "operator-1", "Técnico Um", "AJP", _operatorIdentity.Fingerprint.ToString()),
                new AcceptPairing(),
                _listenerCancellation.Token);
            (ClientConnection, VerifiedOperator) = await serverSide.Task.WaitAsync(Wait);
        }

        private async Task<LanAuthenticatedConnection> ConnectWithRetryAsync(int port)
        {
            var connector = new LanTlsConnector();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return await connector.ConnectAsync(
                        IPAddress.Loopback.ToString(),
                        port,
                        _operatorIdentity,
                        _clientIdentity.Fingerprint,
                        TimeSpan.FromSeconds(5),
                        _listenerCancellation.Token);
                }
                catch (LanConnectionException exception) when (
                    exception.Failure == LanConnectionFailure.ConnectionRefused && attempt < 40)
                {
                    await Task.Delay(25);
                }
            }
        }

        private static int ReserveLoopbackPort()
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            return port;
        }
    }

    private sealed class AcceptPairing : ILanPairingApproval
    {
        public ValueTask<bool> ConfirmPeerAsync(LanIdentityClaim peerClaim, CertificateFingerprint authenticatedFingerprint, CancellationToken cancellationToken) =>
            ValueTask.FromResult(true);
    }
}
