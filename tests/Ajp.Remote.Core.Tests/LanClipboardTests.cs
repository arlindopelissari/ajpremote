using Ajp.Remote.Core.Lan;
using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;

namespace Ajp.Remote.Core.Tests;

public sealed partial class LanSessionTests
{
    private const AccessScope ViewAndClipboard = AccessScope.ViewScreen | AccessScope.ShareClipboard;

    [TestMethod]
    [Timeout(60_000)]
    public async Task GrantedClipboardTravelsBothWaysWithoutEchoOrEarlierContent()
    {
        await using var harness = await ConnectForClipboardAsync(ViewAndClipboard);
        var assisted = new FakeClipboard("copiado antes da sessão");
        var technician = new FakeClipboard("segredo anterior do técnico");
        using var assistedSync = new ClipboardSync(harness.Client, assisted, () => true, () => { });
        using var technicianSync = new ClipboardSync(harness.Operator, technician, () => true, () => { });
        await assistedSync.SendPendingAsync();
        await technicianSync.SendPendingAsync();

        assisted.Copy("do PC acessado");
        await harness.WaitUntilAsync(() => technician.Text == "do PC acessado");
        var large = new string('€', 80_000);
        technician.Copy(large);
        await harness.WaitUntilAsync(() => assisted.Text == large);
        assisted.Copy("fim");
        await harness.WaitUntilAsync(() => technician.Text == "fim");

        // Only the copies made during the session were written: nothing earlier and no echo.
        Assert.IsTrue(assisted.Written.SequenceEqual([large]));
        Assert.IsTrue(technician.Written.SequenceEqual(["do PC acessado", "fim"]));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ClipboardWithoutPermissionIsRefusedOnBothSides()
    {
        await using var harness = await ConnectForClipboardAsync(AccessScope.ViewScreen);
        Assert.IsFalse(harness.Client.CanShareClipboard);
        Assert.IsFalse(harness.Operator.CanShareClipboard);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => harness.Client.SendClipboardTextAsync("x", CancellationToken.None));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => harness.Operator.SendClipboardTextAsync("x", CancellationToken.None));

        // A modified technician app that skips its own check must still change nothing here.
        var assisted = new FakeClipboard("original");
        using var sync = new ClipboardSync(harness.Client, assisted, () => true, () => { });
        await harness.Operator.Transport!.SendAsync(PeerChannel.Clipboard, ClipboardTextCodec.Split("invasor")[0], CancellationToken.None);
        await harness.WaitUntilAsync(() => harness.Client.DroppedUnauthorizedMessages == 1);
        Assert.AreEqual("original", assisted.Text);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EndingTheSessionStopsClipboardSharing()
    {
        await using var harness = await ConnectForClipboardAsync(ViewAndClipboard);
        var assisted = new FakeClipboard("original");
        using var sync = new ClipboardSync(harness.Client, assisted, () => true, () => { });
        await harness.Client.EndByUserAsync();

        assisted.Copy("depois do fim");
        await sync.Receiving.WaitAsync(Wait);
        Assert.AreEqual(0, assisted.Reads);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => harness.Client.SendClipboardTextAsync("x", CancellationToken.None));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TechnicianTextWaitsForTheViewerAndPrivateOrOversizedTextIsNotSent()
    {
        await using var harness = await ConnectForClipboardAsync(ViewAndClipboard);
        var assisted = new FakeClipboard(null);
        var technician = new FakeClipboard(null);
        var viewerActive = false;
        var refused = 0;
        using var assistedSync = new ClipboardSync(harness.Client, assisted, () => true, () => { });
        using var technicianSync = new ClipboardSync(harness.Operator, technician, () => viewerActive, () => refused++);

        technician.Copy("em outro programa");
        Assert.AreEqual(0, technician.Reads);
        technician.Copy("para colar");
        viewerActive = true;
        await technicianSync.SendPendingAsync();
        await harness.WaitUntilAsync(() => assisted.Text == "para colar");

        technician.Copy("senha", isPrivate: true);
        technician.Copy(new string('x', ClipboardTextCodec.MaximumTextBytes + 1));
        Assert.AreEqual(1, refused);
        technician.Copy("último");
        await harness.WaitUntilAsync(() => assisted.Text == "último");
        Assert.IsTrue(assisted.Written.SequenceEqual(["para colar", "último"]));
    }

    private static async Task<LanHarness> ConnectForClipboardAsync(AccessScope granted)
    {
        var harness = await LanHarness.CreateAsync(new ScriptedConsent(ConsentDecision.Accept(granted, TimeSpan.FromMinutes(5))));
        harness.Start(ViewAndClipboard);
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Connected);
        await harness.WaitClientStateAsync(SessionState.Connected);
        return harness;
    }

    private sealed class FakeClipboard(string? text) : ILocalClipboard
    {
        private bool _isPrivate;

        public event EventHandler? Changed;

        public uint Sequence { get; private set; } = 1;

        public string? Text { get; private set; } = text;

        public int Reads { get; private set; }

        public List<string> Written { get; } = [];

        public void Copy(string value, bool isPrivate = false)
        {
            _isPrivate = isPrivate;
            Text = value;
            Sequence++;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public ValueTask<string?> ReadShareableTextAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return ValueTask.FromResult(_isPrivate ? null : Text);
        }

        public ValueTask WriteTextAsync(string value, Func<bool> isStillAllowed, CancellationToken cancellationToken)
        {
            if (isStillAllowed() && Text != value)
            {
                Written.Add(value);
                Sequence++;
                Text = value;
                Changed?.Invoke(this, EventArgs.Empty);
            }

            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
