using Ajp.Remote.Core.Lan;
using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;
using Ajp.Remote.Transport.Lan;
using Ajp.Remote.Transport.Wan;

namespace Ajp.Remote.Core.Tests;

/// <summary>Runs against a real relay when AJP_TEST_RELAY points to it (for example, wrangler dev); otherwise inconclusive.</summary>
[TestClass]
public sealed class WanRelayTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [TestMethod]
    [Timeout(60_000)]
    public async Task SessionOpensByIdWithConsentAndEndsOnBothSides()
    {
        await using var assisted = await Pc.OnlineAsync();
        await using var technician = await Pc.OnlineAsync();
        Assert.AreEqual(assisted.Id, await assisted.Client.RegisterAsync(isTemporary: true, CancellationToken.None));

        var calling = technician.Client.CallAsync(technician.Id, assisted.Id, knownFingerprint: null, CancellationToken.None);
        var call = await assisted.NextCall.WaitAsync(Wait);
        Assert.AreEqual(technician.Id, call.CallerId);
        Assert.AreEqual(technician.Identity.Fingerprint, call.CallerFingerprint);
        await using var incoming = await assisted.Client.AnswerAsync(assisted.Id, call, CancellationToken.None);
        await using var outgoing = await calling.WaitAsync(Wait);
        Assert.IsTrue(incoming.IsInternet && outgoing.IsInternet);

        var accepting = LanPairingHandshake.AcceptOperatorAsync(
            incoming, assisted.Claim(LanPeerRole.Client), new PinnedPeerApproval(call.CallerFingerprint), CancellationToken.None).AsTask();
        var verifiedClient = await LanPairingHandshake.PairWithClientAsync(
            outgoing, technician.Claim(LanPeerRole.Operator), new PinnedPeerApproval(outgoing.PeerFingerprint), CancellationToken.None);
        using var machine = new SessionStateMachine();
        await using var client = new LanClientSession(incoming, await accepting, machine, new AcceptView());
        await using var session = new LanOperatorSession(outgoing, verifiedClient);
        var clientRun = client.RunAsync(CancellationToken.None);
        var operatorRun = session.RunAsync(AccessScope.ViewScreen, CancellationToken.None);
        await UntilAsync(() => session.State == LanOperatorSessionState.Connected && machine.Snapshot.State == SessionState.Connected);

        await client.EndByUserAsync();
        await Task.WhenAll(clientRun, operatorRun).WaitAsync(Wait);
        Assert.AreEqual("client_ended", session.TerminationReason);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ChangedIdentityIsRefusedAndRefusalLooksUnavailable()
    {
        await using var assisted = await Pc.OnlineAsync();
        await using var technician = await Pc.OnlineAsync();
        using var other = LanLocalIdentity.CreateTemporary("other");

        var calling = technician.Client.CallAsync(technician.Id, assisted.Id, other.Fingerprint, CancellationToken.None);
        var answering = assisted.Client.AnswerAsync(assisted.Id, await assisted.NextCall.WaitAsync(Wait), CancellationToken.None);
        var failure = await Assert.ThrowsExactlyAsync<WanRelayException>(() => calling);
        Assert.AreEqual(WanFailure.IdentityRejected, failure.Failure);
        await Assert.ThrowsExactlyAsync<WanRelayException>(() => answering);

        assisted.Accepts = false;
        failure = await Assert.ThrowsExactlyAsync<WanRelayException>(() =>
            technician.Client.CallAsync(technician.Id, assisted.Id, knownFingerprint: null, CancellationToken.None));
        Assert.AreEqual(WanFailure.TargetUnavailable, failure.Failure);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SecondConnectionOfTheSameIdentityReplacesTheFirst()
    {
        await using var first = await Pc.OnlineAsync();
        using var cancellation = new CancellationTokenSource();
        var second = first.Client.RunOnlineAsync(first.Id, () => { }, _ => false, cancellation.Token);
        var failure = await Assert.ThrowsExactlyAsync<WanRelayException>(() => first.Running.WaitAsync(Wait));
        Assert.AreEqual(WanFailure.Replaced, failure.Failure);
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => second);
    }

    [TestMethod]
    public void OnlyHttpsOrLoopbackServersAreAccepted()
    {
        using var identity = LanLocalIdentity.CreateTemporary("pc");
        foreach (var server in new[] { "http://remote.example.com", "http://192.168.0.2:8787", "https://user:x@remote.example.com", "ftp://127.0.0.1" })
        {
            Assert.ThrowsExactly<ArgumentException>(() => new WanRelayClient(new Uri(server), identity), server);
        }

        new WanRelayClient(new Uri("https://remote.example.com"), identity).Dispose();
        new WanRelayClient(new Uri("http://127.0.0.1:8787"), identity).Dispose();
    }

    [TestMethod]
    public void RemoteIdAcceptsTypedSpacesOnly()
    {
        Assert.IsTrue(RemoteId.TryParse(" 123 456 789 012 ", out var id));
        Assert.AreEqual("123456789012", id);
        Assert.AreEqual("123 456 789 012", RemoteId.Format(id));
        foreach (var text in new[] { null, "", "012345678901", "12345678901", "1234567890123", "12345678901a", "١٢٣٤٥٦٧٨٩٠١٢", "192.168.0.10" })
        {
            Assert.IsFalse(RemoteId.TryParse(text, out _), text);
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Wait);
        while (!condition())
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class AcceptView : IConsentPrompt
    {
        public ValueTask<ConsentDecision> RequestConsentAsync(ConsentRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(5)));
    }

    private sealed class Pc : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource<WanIncomingCall> _call = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Pc(Uri server) => Client = new WanRelayClient(server, Identity);

        public LanLocalIdentity Identity { get; } = LanLocalIdentity.CreateTemporary("pc");

        public WanRelayClient Client { get; }

        public string Id { get; private set; } = string.Empty;

        public Task Running { get; private set; } = Task.CompletedTask;

        public Task<WanIncomingCall> NextCall => _call.Task;

        public bool Accepts { get; set; } = true;

        public static async Task<Pc> OnlineAsync()
        {
            if (Environment.GetEnvironmentVariable("AJP_TEST_RELAY") is not { Length: > 0 } server)
            {
                throw new AssertInconclusiveException("Defina AJP_TEST_RELAY com o endereço do relay local.");
            }

            var pc = new Pc(new Uri(server));
            pc.Id = await pc.Client.RegisterAsync(isTemporary: true, CancellationToken.None);
            var online = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pc.Running = pc.Client.RunOnlineAsync(
                pc.Id,
                () => online.TrySetResult(),
                call =>
                {
                    pc._call.TrySetResult(call);
                    return pc.Accepts;
                },
                pc._cancellation.Token);
            await (await Task.WhenAny(online.Task, pc.Running)).WaitAsync(Wait);
            return pc;
        }

        public LanIdentityClaim Claim(LanPeerRole role) => new(role, Id, RemoteId.Format(Id), "—", Identity.Fingerprint.ToString());

        public async ValueTask DisposeAsync()
        {
            await _cancellation.CancelAsync();
            await Running.ContinueWith(task => _ = task.Exception, TaskScheduler.Default);
            Client.Dispose();
            Identity.Dispose();
            _cancellation.Dispose();
        }
    }
}
