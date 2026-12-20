using System.Runtime.InteropServices;
using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Input.Windows;
using Ajp.Remote.Protocol;

namespace Ajp.Remote.Capture.Windows.Tests;

/// <summary>Uses a recorded sender: these tests never move the real pointer or type anything.</summary>
[TestClass]
public sealed class SendInputSinkTests
{
    private readonly List<SendInputSink.NativeInput> _sent = [];
    private bool _accept = true;

    [TestMethod]
    public void NativeStructureMatchesTheWindowsLayout() =>
        Assert.AreEqual(40, Marshal.SizeOf<SendInputSink.NativeInput>());

    [TestMethod]
    public void RevocationBlocksInputAndReleasesWhatWasHeld()
    {
        using var machine = Connect(AccessScope.ViewScreen | AccessScope.ControlInput);
        var authorization = machine.GetAuthorization(AccessScope.ControlInput);
        var sink = CreateSink();
        sink.Apply(authorization, new KeyboardKey(0x11, true));
        sink.Apply(authorization, new PointerButton(PointerButtonKind.Left, true, 10, 20));
        _sent.Clear();

        machine.Revoke();
        Assert.ThrowsExactly<OperationCanceledException>(() => sink.Apply(authorization, new KeyboardKey(0x41, true)));
        Assert.IsEmpty(_sent);

        sink.ReleaseAll();
        Assert.HasCount(2, _sent);
        Assert.AreEqual(2u, _sent[0].Data.Keyboard.Flags);
        Assert.AreEqual(SendInputSink.MouseFlags.LeftUp, _sent[1].Data.Mouse.Flags);
        sink.ReleaseAll();
        Assert.HasCount(2, _sent);
    }

    [TestMethod]
    public void ViewOnlyAuthorizationCannotControl()
    {
        using var machine = Connect(AccessScope.ViewScreen);
        var authorization = machine.GetAuthorization(AccessScope.ViewScreen);

        Assert.ThrowsExactly<UnauthorizedAccessException>(() => CreateSink().Apply(authorization, new PointerMove(1, 1, 1)));
        Assert.IsEmpty(_sent);
    }

    [TestMethod]
    public void StaleMovementAndReleasesNeverPressedAreIgnored()
    {
        using var machine = Connect(AccessScope.ViewScreen | AccessScope.ControlInput);
        var authorization = machine.GetAuthorization(AccessScope.ControlInput);
        var sink = CreateSink();

        sink.Apply(authorization, new PointerMove(5, 1, 1));
        sink.Apply(authorization, new PointerMove(4, 2, 2));
        sink.Apply(authorization, new KeyboardKey(0x41, false));
        sink.Apply(authorization, new PointerButton(PointerButtonKind.Right, false, 1, 1));
        Assert.HasCount(1, _sent);

        sink.Apply(authorization, new PointerMove(6, 3, 3));
        Assert.HasCount(2, _sent);
    }

    [TestMethod]
    public void RefusalByWindowsIsReportedAndNotTrackedAsHeld()
    {
        using var machine = Connect(AccessScope.ViewScreen | AccessScope.ControlInput);
        var sink = CreateSink();
        _accept = false;

        Assert.IsFalse(sink.Apply(machine.GetAuthorization(AccessScope.ControlInput), new KeyboardKey(0x41, true)));
        _sent.Clear();
        sink.ReleaseAll();
        Assert.IsEmpty(_sent);
    }

    private SendInputSink CreateSink() => new(input =>
    {
        _sent.Add(input);
        return _accept;
    });

    private static SessionStateMachine Connect(AccessScope scope)
    {
        var machine = new SessionStateMachine();
        machine.Request(new ConsentRequest(Guid.NewGuid(), TechnicianIdentity.CreateVerifiedForTesting("operator-1", "Técnico", "AJP"), scope));
        machine.Accept(scope, TimeSpan.FromMinutes(1));
        machine.BeginNegotiation();
        machine.MarkConnected();
        return machine;
    }
}
