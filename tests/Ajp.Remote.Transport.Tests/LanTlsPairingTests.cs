using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Transport.Tests;

[TestClass]
public sealed class LanTlsPairingTests
{
    [TestMethod]
    public void VerifiedPeerIdentityCannotBeConstructedByCaller()
    {
        Assert.IsEmpty(typeof(VerifiedLanPeerIdentity).GetConstructors());
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task MutualTlsPairingAndSignalingWorkOnLoopbackAndRejectReplay()
    {
        using var clientIdentity = LanLocalIdentity.CreateTemporary("client-loopback");
        using var operatorIdentity = LanLocalIdentity.CreateTemporary("operator-loopback");
        var pins = new ProcessCertificatePinAuthorizer();
        pins.TrustForProcessLifetime(LanPeerRole.Operator, operatorIdentity.Fingerprint);
        var port = ReserveLoopbackPort();
        var listener = new LanTlsListener(
            new LanListenerOptions([IPAddress.Loopback], port, HandshakeTimeout: TimeSpan.FromSeconds(3)),
            clientIdentity,
            pins);
        using var listenerCancellation = new CancellationTokenSource();
        var releaseServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverPeer = new TaskCompletionSource<VerifiedLanPeerIdentity>(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<SignalingEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replayRejected = new TaskCompletionSource<ProtocolValidationException>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionId = Guid.NewGuid();
        var messageId = Guid.NewGuid();

        var listenerTask = listener.RunAsync(async (connection, cancellationToken) =>
        {
            try
            {
                var verifiedOperator = await LanPairingHandshake.AcceptOperatorAsync(
                    connection,
                    Claim(LanPeerRole.Client, "client-1", clientIdentity),
                    AcceptAllApproval.Instance,
                    cancellationToken);
                serverPeer.TrySetResult(verifiedOperator);
                await using var channel = LanSignalingChannel.CreateAfterPairing(connection, verifiedOperator, sessionId);
                received.TrySetResult(await channel.ReceiveAsync(cancellationToken));
                try
                {
                    await channel.ReceiveAsync(cancellationToken);
                }
                catch (ProtocolValidationException exception)
                {
                    replayRejected.TrySetResult(exception);
                }
                await releaseServer.Task.WaitAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                serverPeer.TrySetException(exception);
                received.TrySetException(exception);
                replayRejected.TrySetException(exception);
            }
        }, listenerCancellation.Token);

        try
        {
            await using var operatorConnection = await ConnectWithRetryAsync(
                port,
                operatorIdentity,
                clientIdentity.Fingerprint,
                listenerCancellation.Token);
            var verifiedClient = await LanPairingHandshake.PairWithClientAsync(
                operatorConnection,
                Claim(LanPeerRole.Operator, "operator-1", operatorIdentity),
                AcceptAllApproval.Instance,
                listenerCancellation.Token);
            var verifiedOperator = await serverPeer.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.AreEqual(LanPeerRole.Client, verifiedClient.Role);
            Assert.AreEqual(LanPeerRole.Operator, verifiedOperator.Role);
            Assert.AreEqual(operatorIdentity.Fingerprint, verifiedOperator.Fingerprint);
            Assert.AreEqual(clientIdentity.Fingerprint, verifiedClient.Fingerprint);

            await using var channel = LanSignalingChannel.CreateAfterPairing(
                operatorConnection,
                verifiedClient,
                sessionId);
            var envelope = new SignalingEnvelope(
                ProtocolConstants.CurrentVersion,
                SignalingMessageType.Heartbeat,
                sessionId,
                messageId,
                JsonSerializer.SerializeToElement(new HeartbeatPayload(1), ProtocolJson.Options));
            await channel.SendAsync(envelope, listenerCancellation.Token);
            await channel.SendAsync(envelope, listenerCancellation.Token);

            Assert.AreEqual(messageId, (await received.Task.WaitAsync(TimeSpan.FromSeconds(3))).MessageId);
            Assert.AreEqual("replayed_message", (await replayRejected.Task.WaitAsync(TimeSpan.FromSeconds(3))).Code);
        }
        finally
        {
            releaseServer.TrySetResult();
            listenerCancellation.Cancel();
            await listenerTask.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task ConnectorRejectsChangedServerCertificate()
    {
        using var expectedClient = LanLocalIdentity.CreateTemporary("client-expected");
        using var changedClient = LanLocalIdentity.CreateTemporary("client-changed");
        using var operatorIdentity = LanLocalIdentity.CreateTemporary("operator-loopback");
        var pins = new ProcessCertificatePinAuthorizer();
        pins.TrustForProcessLifetime(LanPeerRole.Operator, operatorIdentity.Fingerprint);
        var port = ReserveLoopbackPort();
        var listener = new LanTlsListener(
            new LanListenerOptions([IPAddress.Loopback], port, HandshakeTimeout: TimeSpan.FromSeconds(3)),
            changedClient,
            pins);
        using var listenerCancellation = new CancellationTokenSource();
        var listenerTask = listener.RunAsync(
            (_, _) => ValueTask.CompletedTask,
            listenerCancellation.Token);

        try
        {
            var exception = await Assert.ThrowsExactlyAsync<LanConnectionException>(async () =>
                await ConnectWithRetryAsync(
                    port,
                    operatorIdentity,
                    expectedClient.Fingerprint,
                    listenerCancellation.Token));

            Assert.AreEqual(LanConnectionFailure.TlsAuthenticationFailed, exception.Failure);
        }
        finally
        {
            listenerCancellation.Cancel();
            await listenerTask.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task ListenerRejectsOperatorWithoutPin()
    {
        using var clientIdentity = LanLocalIdentity.CreateTemporary("client-loopback");
        using var operatorIdentity = LanLocalIdentity.CreateTemporary("operator-unpinned");
        var pins = new ProcessCertificatePinAuthorizer();
        var port = ReserveLoopbackPort();
        var handlerCalled = false;
        var listener = new LanTlsListener(
            new LanListenerOptions([IPAddress.Loopback], port, HandshakeTimeout: TimeSpan.FromSeconds(3)),
            clientIdentity,
            pins);
        using var listenerCancellation = new CancellationTokenSource();
        var listenerTask = listener.RunAsync(
            (_, _) =>
            {
                handlerCalled = true;
                return ValueTask.CompletedTask;
            },
            listenerCancellation.Token);

        try
        {
            var rejected = false;
            try
            {
                await using var connection = await ConnectWithRetryAsync(
                    port,
                    operatorIdentity,
                    clientIdentity.Fingerprint,
                    listenerCancellation.Token);
                // With TLS 1.3 the client side may finish before the server rejects the client certificate;
                // the rejection then surfaces on the first read.
                await connection.Stream.ReadExactlyAsync(new byte[1], listenerCancellation.Token);
            }
            catch (LanConnectionException exception)
            {
                Assert.AreEqual(LanConnectionFailure.TlsAuthenticationFailed, exception.Failure);
                rejected = true;
            }
            catch (Exception exception) when (exception is IOException or System.Security.Authentication.AuthenticationException)
            {
                rejected = true;
            }

            Assert.IsTrue(rejected, "O técnico sem pin não deveria ser aceito.");
            Assert.IsFalse(handlerCalled);
        }
        finally
        {
            listenerCancellation.Cancel();
            await listenerTask.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task EveryBindAddressAcceptsEvenWhenThereAreMoreAddressesThanSessionSlots()
    {
        using var clientIdentity = LanLocalIdentity.CreateTemporary("client-many-binds");
        using var operatorIdentity = LanLocalIdentity.CreateTemporary("operator-many-binds");
        IPAddress[] addresses = [IPAddress.Loopback, IPAddress.Parse("127.0.0.2"), IPAddress.Parse("127.0.0.3")];
        foreach (var address in addresses)
        {
            // A new listener each time: the first connection must work on any address.
            await RunWithListenerAsync(addresses, clientIdentity, operatorIdentity, async (port, _) =>
            {
                await using var connection = await new LanTlsConnector().ConnectAsync(
                    address.ToString(),
                    port,
                    operatorIdentity,
                    clientIdentity.Fingerprint,
                    TimeSpan.FromSeconds(2),
                    CancellationToken.None);
                Assert.AreEqual(clientIdentity.Fingerprint, connection.PeerFingerprint);
            });
        }
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task IdleUnauthenticatedPeersDoNotBlockThePinnedOperator()
    {
        using var clientIdentity = LanLocalIdentity.CreateTemporary("client-idle-peers");
        using var operatorIdentity = LanLocalIdentity.CreateTemporary("operator-idle-peers");
        await RunWithListenerAsync([IPAddress.Loopback], clientIdentity, operatorIdentity, async (port, _) =>
        {
            var idle = new List<TcpClient>();
            try
            {
                // Above the per-address limit, from a source other than the operator's.
                for (var index = 0; index < 8; index++)
                {
                    var peer = new TcpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
                    idle.Add(peer);
                    await peer.ConnectAsync(IPAddress.Loopback, port);
                }

                await using var connection = await new LanTlsConnector().ConnectAsync(
                    IPAddress.Loopback.ToString(),
                    port,
                    operatorIdentity,
                    clientIdentity.Fingerprint,
                    TimeSpan.FromSeconds(2),
                    CancellationToken.None);
                Assert.AreEqual(clientIdentity.Fingerprint, connection.PeerFingerprint);

                // The peer above the limit is closed instead of being kept waiting.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var closed = false;
                try
                {
                    closed = await idle[^1].GetStream().ReadAsync(new byte[1], timeout.Token) == 0;
                }
                catch (IOException)
                {
                    closed = true;
                }

                Assert.IsTrue(closed);
            }
            finally
            {
                idle.ForEach(peer => peer.Dispose());
            }
        });
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task AuthenticatedConnectionsAboveTheSessionLimitAreClosedAndSlotsAreReleased()
    {
        using var clientIdentity = LanLocalIdentity.CreateTemporary("client-slots");
        using var operatorIdentity = LanLocalIdentity.CreateTemporary("operator-slots");
        await RunWithListenerAsync([IPAddress.Loopback], clientIdentity, operatorIdentity, async (port, handled) =>
        {
            async Task<LanAuthenticatedConnection> ConnectAsync() =>
                await ConnectWithRetryAsync(port, operatorIdentity, clientIdentity.Fingerprint, CancellationToken.None);

            var first = await ConnectAsync();
            await handled.WaitAsync(TimeSpan.FromSeconds(3));
            await using (var extra = await ConnectAsync())
            {
                Assert.IsTrue(await IsClosedByPeerAsync(extra));
            }

            await first.DisposeAsync();
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await using var next = await ConnectAsync();
                if (await handled.WaitAsync(TimeSpan.FromMilliseconds(100)))
                {
                    return;
                }
            }

            Assert.Fail("A vaga de sessão não foi liberada.");
        }, sessionSlots: 1);
    }

    private static async Task<bool> IsClosedByPeerAsync(LanAuthenticatedConnection connection)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            return await connection.Stream.ReadAsync(new byte[1], timeout.Token) == 0;
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>The handler signals the semaphore and holds the connection until the peer closes it.</summary>
    private static async Task RunWithListenerAsync(
        IPAddress[] addresses,
        LanLocalIdentity clientIdentity,
        LanLocalIdentity operatorIdentity,
        Func<int, SemaphoreSlim, Task> scenario,
        int sessionSlots = 2)
    {
        var pins = new ProcessCertificatePinAuthorizer();
        pins.TrustForProcessLifetime(LanPeerRole.Operator, operatorIdentity.Fingerprint);
        var port = ReserveLoopbackPort();
        using var handled = new SemaphoreSlim(0);
        using var cancellation = new CancellationTokenSource();
        var listenerTask = new LanTlsListener(
            new LanListenerOptions(addresses, port, MaximumConcurrentConnections: sessionSlots),
            clientIdentity,
            pins).RunAsync(
                async (connection, cancellationToken) =>
                {
                    handled.Release();
                    _ = await connection.Stream.ReadAsync(new byte[1], cancellationToken);
                },
                cancellation.Token);
        try
        {
            await scenario(port, handled);
        }
        finally
        {
            await cancellation.CancelAsync();
            await listenerTask.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [TestMethod]
    public void OneTimePinIsConsumedAndRevocationRemovesTrust()
    {
        using var identity = LanLocalIdentity.CreateTemporary("operator-pin");
        var pins = new ProcessCertificatePinAuthorizer();

        pins.AuthorizeOnce(LanPeerRole.Operator, identity.Fingerprint);
        Assert.IsFalse(pins.TryAuthorize(LanPeerRole.Client, identity.Fingerprint));
        Assert.IsTrue(pins.TryAuthorize(LanPeerRole.Operator, identity.Fingerprint));
        Assert.IsFalse(pins.TryAuthorize(LanPeerRole.Operator, identity.Fingerprint));

        pins.TrustForProcessLifetime(LanPeerRole.Operator, identity.Fingerprint);
        Assert.IsTrue(pins.TryAuthorize(LanPeerRole.Operator, identity.Fingerprint));
        pins.Revoke(LanPeerRole.Operator, identity.Fingerprint);
        Assert.IsFalse(pins.TryAuthorize(LanPeerRole.Operator, identity.Fingerprint));
    }

    [TestMethod]
    public async Task SignalingRejectsFrameLargerThanProtocolLimit()
    {
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, ProtocolConstants.MaximumEnvelopeBytes + 1);
        await using var stream = new MemoryStream(header);

        var readMethod = typeof(LanPairingHandshake).Assembly
            .GetType("Ajp.Remote.Transport.Lan.LanFrameProtocol", throwOnError: true)!
            .GetMethod("ReadJsonAsync")!;
        var generic = readMethod.MakeGenericMethod(typeof(SignalingEnvelope));
        var result = (ValueTask<SignalingEnvelope>)generic.Invoke(
            null,
            [stream, ProtocolConstants.MaximumEnvelopeBytes, CancellationToken.None])!;

        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await result);
    }

    private static LanIdentityClaim Claim(LanPeerRole role, string subjectId, LanLocalIdentity identity) =>
        new(role, subjectId, subjectId, "AJP", identity.Fingerprint.ToString());

    private static int ReserveLoopbackPort()
    {
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        return port;
    }

    private static async ValueTask<LanAuthenticatedConnection> ConnectWithRetryAsync(
        int port,
        LanLocalIdentity operatorIdentity,
        CertificateFingerprint expectedClientFingerprint,
        CancellationToken cancellationToken)
    {
        var connector = new LanTlsConnector();
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                return await connector.ConnectAsync(
                    IPAddress.Loopback.ToString(),
                    port,
                    operatorIdentity,
                    expectedClientFingerprint,
                    TimeSpan.FromSeconds(3),
                    cancellationToken);
            }
            catch (LanConnectionException exception) when (
                exception.Failure == LanConnectionFailure.ConnectionRefused && attempt < 19)
            {
                await Task.Delay(25, cancellationToken);
            }
        }

        throw new AssertFailedException("O listener loopback não iniciou dentro do prazo.");
    }

    private sealed class AcceptAllApproval : ILanPairingApproval
    {
        public static AcceptAllApproval Instance { get; } = new();

        public ValueTask<bool> ConfirmPeerAsync(
            LanIdentityClaim peerClaim,
            CertificateFingerprint authenticatedFingerprint,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(true);
    }
}
