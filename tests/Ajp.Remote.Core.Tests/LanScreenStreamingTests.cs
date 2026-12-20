using Ajp.Remote.Core.Lan;
using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Protocol;

namespace Ajp.Remote.Core.Tests;

public sealed partial class LanSessionTests
{
    [TestMethod]
    [Timeout(60_000)]
    public async Task ViewOnlyConsentStreamsScreenFramesToTechnician()
    {
        var source = new CountingScreenSource(payloadBytes: 40_000);
        await using var harness = await LanHarness.CreateAsync(
            new ScriptedConsent(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(5))),
            screenSource: source);
        harness.Start(ViewAndControl);
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Connected);

        using var timeout = new CancellationTokenSource(Wait);
        var received = new List<ScreenFrame>();
        await foreach (var frame in harness.Operator.ReadScreenFramesAsync(timeout.Token))
        {
            received.Add(frame);
            if (received.Count == 3)
            {
                break;
            }
        }

        Assert.IsTrue(received.All(frame => frame.Width == 800 && frame.Height == 600 && frame.Data.Length == 40_000));
        Assert.IsTrue(received.Zip(received.Skip(1)).All(pair => pair.Second.FrameId > pair.First.FrameId));
        Assert.IsGreaterThanOrEqualTo(3L, harness.Client.ScreenFramesSent);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RejectedRequestNeverCapturesTheScreen()
    {
        var source = new CountingScreenSource(payloadBytes: 1000);
        await using var harness = await LanHarness.CreateAsync(new ScriptedConsent(ConsentDecision.Reject()), screenSource: source);
        harness.Start(ViewAndControl);

        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Rejected);
        await harness.Client.Completion.WaitAsync(Wait);

        Assert.AreEqual(0, source.Captures);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RevocationStopsCaptureImmediately()
    {
        var source = new CountingScreenSource(payloadBytes: 1000);
        await using var harness = await LanHarness.CreateAsync(
            new ScriptedConsent(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(5))),
            screenSource: source);
        harness.Start(AccessScope.ViewScreen);
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Connected);
        await harness.WaitUntilAsync(() => source.Captures >= 2);

        harness.Machine.Revoke();
        await harness.Client.ScreenStreamCompletion.WaitAsync(Wait);
        var capturesAtStop = source.Captures;
        await Task.Delay(200);

        Assert.AreEqual(capturesAtStop, source.Captures, "Nenhuma captura pode ocorrer após a revogação.");
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Ended);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CaptureFailureEndsBothSides()
    {
        var source = new CountingScreenSource(payloadBytes: 1000) { FailAfter = 1 };
        await using var harness = await LanHarness.CreateAsync(
            new ScriptedConsent(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(5))),
            screenSource: source);
        harness.Start(AccessScope.ViewScreen);

        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Ended);
        await harness.Client.Completion.WaitAsync(Wait);

        Assert.AreEqual("capture_failed", harness.Client.TerminationReason);
        Assert.AreEqual("peer_error", harness.Operator.TerminationReason);
    }

    /// <summary>The library default delivers about 1.3 frames/s here; remote control needs several.</summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task FullHdSizedFramesSustainUsableRate()
    {
        await using var harness = await LanHarness.CreateAsync(
            new ScriptedConsent(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(5))),
            screenSource: new CountingScreenSource(payloadBytes: 170_000));
        harness.Start(AccessScope.ViewScreen);
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Connected);

        using var window = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var frames = 0;
        try
        {
            await foreach (var _ in harness.Operator.ReadScreenFramesAsync(window.Token))
            {
                frames++;
            }
        }
        catch (OperationCanceledException)
        {
        }

        Assert.IsGreaterThanOrEqualTo(20, frames);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(true, ScreenFrameFormat.H264)]
    [DataRow(false, ScreenFrameFormat.Jpeg)]
    public async Task AssistedPcSendsH264OnlyWhenTheViewerAnnouncedIt(bool viewerOffersH264, ScreenFrameFormat expected)
    {
        var source = new CountingScreenSource(payloadBytes: 1000);
        await using var harness = await LanHarness.CreateAsync(
            new ScriptedConsent(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(5))),
            screenSource: source,
            offersH264Screen: viewerOffersH264);
        harness.Start(AccessScope.ViewScreen);
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Connected);

        using var timeout = new CancellationTokenSource(Wait);
        var received = new List<ScreenFrame>();
        await foreach (var frame in harness.Operator.ReadScreenFramesAsync(timeout.Token))
        {
            received.Add(frame);
            if (received.Count == 3)
            {
                break;
            }
        }

        Assert.IsTrue(received.All(frame => frame.Format == expected));
        Assert.AreEqual(expected, source.LastPreferred);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task JpegFallbackStillReachesAViewerThatAnnouncedH264()
    {
        // This Windows has no H.264 encoder: the source answers in JPEG, which the viewer always decodes.
        var source = new CountingScreenSource(payloadBytes: 1000) { HonorsPreferred = false };
        await using var harness = await LanHarness.CreateAsync(
            new ScriptedConsent(ConsentDecision.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(5))),
            screenSource: source,
            offersH264Screen: true);
        harness.Start(AccessScope.ViewScreen);
        await harness.WaitOperatorStateAsync(LanOperatorSessionState.Connected);

        using var timeout = new CancellationTokenSource(Wait);
        await foreach (var frame in harness.Operator.ReadScreenFramesAsync(timeout.Token))
        {
            Assert.AreEqual(ScreenFrameFormat.Jpeg, frame.Format);
            break;
        }

        Assert.AreEqual(ScreenFrameFormat.H264, source.LastPreferred);
    }

    private sealed class CountingScreenSource(int payloadBytes) : IScreenFrameSource
    {
        private int _captures;
        private int _lastPreferred = -1;

        public ScreenFrameFormat? LastPreferred => Volatile.Read(ref _lastPreferred) is var value and >= 0 ? (ScreenFrameFormat)value : null;

        /// <summary>When false, behaves like a PC without an H.264 encoder and always answers in JPEG.</summary>
        public bool HonorsPreferred { get; init; } = true;

        public int Captures => Volatile.Read(ref _captures);

        public int? FailAfter { get; init; }

        public ValueTask<EncodedScreenImage?> CaptureAsync(CancellationToken cancellationToken) =>
            CaptureAsync(ScreenFrameFormat.Jpeg, cancellationToken);

        public ValueTask<EncodedScreenImage?> CaptureAsync(ScreenFrameFormat preferred, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _lastPreferred, (int)preferred);
            var format = HonorsPreferred ? preferred : ScreenFrameFormat.Jpeg;
            var count = Interlocked.Increment(ref _captures);
            if (count > FailAfter)
            {
                throw new ScreenCaptureException("falha simulada");
            }

            var data = new byte[payloadBytes];
            data[0] = (byte)count;
            return ValueTask.FromResult<EncodedScreenImage?>(new EncodedScreenImage(format, 800, 600, data));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
