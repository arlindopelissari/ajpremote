using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Protocol;

namespace Ajp.Remote.Core.Tests;

[TestClass]
public sealed class SessionStateMachineTests
{
    private static readonly Guid SessionId = Guid.Parse("b4132139-c890-4c57-95ea-282ec6bf50fd");

    [TestMethod]
    public void ConnectedSessionEnablesOnlyGrantedPermissions()
    {
        var machine = CreateRequestedMachine(AccessScope.ViewScreen | AccessScope.ControlInput);

        machine.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(10));
        Assert.IsFalse(machine.CanCapture, "Captura não pode começar antes da conexão.");
        Assert.IsFalse(machine.CanControl, "Controle não pode começar antes da conexão.");

        machine.BeginNegotiation();
        machine.MarkConnected();

        Assert.IsTrue(machine.CanCapture);
        Assert.IsFalse(machine.CanControl, "Consentimento apenas para visualização não autoriza controle.");
    }

    [TestMethod]
    public void ConnectedSessionWithControlConsentEnablesCaptureAndControl()
    {
        var machine = CreateRequestedMachine(AccessScope.ViewScreen | AccessScope.ControlInput);
        machine.Accept(AccessScope.ViewScreen | AccessScope.ControlInput, TimeSpan.FromMinutes(10));
        machine.BeginNegotiation();
        machine.MarkConnected();

        Assert.IsTrue(machine.CanCapture);
        Assert.IsTrue(machine.CanControl);
    }

    [TestMethod]
    public void RevokeImmediatelyRemovesPermissionsAndEndsSession()
    {
        var machine = CreateConnectedMachine();

        machine.Revoke();

        Assert.AreEqual(SessionState.Ended, machine.Snapshot.State);
        Assert.AreEqual(AccessScope.None, machine.Snapshot.GrantedPermissions);
        Assert.IsNull(machine.Snapshot.ConsentExpiresAt);
        Assert.IsFalse(machine.CanCapture);
        Assert.IsFalse(machine.CanControl);
    }

    [TestMethod]
    public void RevokeCancelsPreviouslyIssuedAuthorization()
    {
        using var machine = CreateConnectedMachine();
        var authorization = machine.GetAuthorization(AccessScope.ViewScreen | AccessScope.ControlInput);

        machine.Revoke();

        Assert.IsTrue(authorization.Ended.IsCancellationRequested);
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            authorization.EnsureActive(AccessScope.ViewScreen));
    }

    [TestMethod]
    public async Task ConsentTimerActivelyExpiresAndCancelsAuthorization()
    {
        using var machine = CreateRequestedMachine(AccessScope.ViewScreen);
        machine.Accept(AccessScope.ViewScreen, TimeSpan.FromMilliseconds(50));
        machine.BeginNegotiation();
        machine.MarkConnected();
        var authorization = machine.GetAuthorization(AccessScope.ViewScreen);
        var expired = new TaskCompletionSource<SessionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        machine.Changed += (_, snapshot) =>
        {
            if (snapshot.State == SessionState.Expired) expired.TrySetResult(snapshot);
        };

        var snapshot = await expired.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual(SessionState.Expired, snapshot.State);
        Assert.IsTrue(authorization.Ended.IsCancellationRequested);
        Assert.IsFalse(machine.CanCapture);
    }

    [TestMethod]
    public void RejectNeverEnablesCaptureOrControl()
    {
        var machine = CreateRequestedMachine(AccessScope.ViewScreen | AccessScope.ControlInput);

        machine.Reject();

        Assert.AreEqual(SessionState.Rejected, machine.Snapshot.State);
        Assert.IsFalse(machine.CanCapture);
        Assert.IsFalse(machine.CanControl);
    }

    [TestMethod]
    public void ConsentExpiryUsesMonotonicElapsedTimeAndFailsClosed()
    {
        var time = new ControllableTimeProvider();
        var machine = CreateRequestedMachine(AccessScope.ViewScreen | AccessScope.ControlInput, time);
        machine.Accept(AccessScope.ViewScreen | AccessScope.ControlInput, TimeSpan.FromMinutes(5));
        machine.BeginNegotiation();
        machine.MarkConnected();
        time.ChangeUtcClock(TimeSpan.FromDays(-3));
        time.AdvanceTimestamp(TimeSpan.FromMinutes(6));

        Assert.IsFalse(machine.CanCapture);
        Assert.IsFalse(machine.CanControl);
        Assert.AreEqual(SessionState.Expired, machine.Snapshot.State);
        Assert.AreEqual(AccessScope.None, machine.Snapshot.GrantedPermissions);
    }

    [TestMethod]
    public void TechnicianIdentityHasNoPublicConstructor()
    {
        Assert.IsEmpty(typeof(TechnicianIdentity).GetConstructors());
    }

    [TestMethod]
    public void RequestControlWithoutViewIsRejected()
    {
        var machine = new SessionStateMachine();

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            machine.Request(CreateRequest(AccessScope.ControlInput)));
    }

    [TestMethod]
    public void AcceptPermissionsOutsideRequestIsRejected()
    {
        var machine = CreateRequestedMachine(AccessScope.ViewScreen);

        Assert.ThrowsExactly<InvalidOperationException>(() => machine.Accept(
            AccessScope.ViewScreen | AccessScope.ControlInput,
            TimeSpan.FromMinutes(10)));

        Assert.AreEqual(SessionState.Requested, machine.Snapshot.State);
        Assert.IsFalse(machine.CanCapture);
    }

    [TestMethod]
    public void AcceptDurationLongerThanEightHoursIsRejected()
    {
        var machine = CreateRequestedMachine(AccessScope.ViewScreen);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            machine.Accept(AccessScope.ViewScreen, TimeSpan.FromHours(8).Add(TimeSpan.FromTicks(1))));
    }

    [TestMethod]
    public void InvalidTransitionIsRejectedWithoutChangingState()
    {
        var machine = CreateRequestedMachine(AccessScope.ViewScreen);

        Assert.ThrowsExactly<InvalidOperationException>(machine.MarkConnected);
        Assert.AreEqual(SessionState.Requested, machine.Snapshot.State);
    }

    private static SessionStateMachine CreateConnectedMachine()
    {
        var machine = CreateRequestedMachine(AccessScope.ViewScreen | AccessScope.ControlInput);
        machine.Accept(AccessScope.ViewScreen | AccessScope.ControlInput, TimeSpan.FromMinutes(10));
        machine.BeginNegotiation();
        machine.MarkConnected();
        return machine;
    }

    [TestMethod]
    public void LazyExpiryObservedByReadRaisesExpiredExactlyOnce()
    {
        // Regression: reading state after the deadline used to expire silently, so listeners
        // (the LAN session) never ended the connection.
        var time = new ControllableTimeProvider();
        using var machine = CreateRequestedMachine(AccessScope.ViewScreen | AccessScope.ControlInput, time);
        machine.Accept(AccessScope.ViewScreen | AccessScope.ControlInput, TimeSpan.FromMinutes(10));
        machine.BeginNegotiation();
        machine.MarkConnected();
        var authorization = machine.GetAuthorization(AccessScope.ControlInput | AccessScope.ViewScreen);
        var expiredEvents = 0;
        machine.Changed += (_, snapshot) =>
        {
            if (snapshot.State == SessionState.Expired) expiredEvents++;
        };

        time.AdvanceTimestamp(TimeSpan.FromMinutes(11));

        Assert.IsFalse(machine.CanControl);
        Assert.IsFalse(machine.CanCapture);
        Assert.AreEqual(SessionState.Expired, machine.Snapshot.State);
        Assert.AreEqual(1, expiredEvents);
        Assert.IsTrue(authorization.Ended.IsCancellationRequested);
    }

    [TestMethod]
    public void LazyExpiryBeforeTransitionIsNotifiedBeforeTheTransition()
    {
        var time = new ControllableTimeProvider();
        using var machine = CreateRequestedMachine(AccessScope.ViewScreen, time);
        machine.Accept(AccessScope.ViewScreen, TimeSpan.FromMinutes(10));
        var states = new List<SessionState>();
        machine.Changed += (_, snapshot) => states.Add(snapshot.State);

        time.AdvanceTimestamp(TimeSpan.FromMinutes(11));
        machine.End();

        CollectionAssert.AreEqual(new[] { SessionState.Expired, SessionState.Ended }, states);
    }

    private static SessionStateMachine CreateRequestedMachine(
        AccessScope requestedScope,
        TimeProvider? timeProvider = null)
    {
        var machine = new SessionStateMachine(timeProvider);
        machine.Request(CreateRequest(requestedScope));
        return machine;
    }

    private static ConsentRequest CreateRequest(
        AccessScope requestedScope,
        TechnicianIdentity? technician = null) =>
        new(
            SessionId,
            technician ?? TechnicianIdentity.CreateVerifiedForTesting("operator-1", "Técnico", "AJP"),
            requestedScope);

    private sealed class ControllableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => _timestamp;

        public void ChangeUtcClock(TimeSpan delta) => _utcNow = _utcNow.Add(delta);

        public void AdvanceTimestamp(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }
}
