using Ajp.Remote.Protocol;

namespace Ajp.Remote.Core.Sessions;

public sealed class SessionStateMachine : IDisposable
{
    private static readonly TimeSpan MaximumConsentDuration = TimeSpan.FromHours(8);
    private readonly object _sync = new();
    private readonly TimeProvider _timeProvider;
    private long? _consentStartedTimestamp;
    private TimeSpan _consentDuration;
    private CancellationTokenSource? _authorizationEnded;
    private ITimer? _consentTimer;
    private SessionSnapshot? _pendingExpiry;
    private SessionSnapshot _snapshot = new(
        Guid.Empty,
        SessionState.Ended,
        null,
        AccessScope.None,
        AccessScope.None,
        null);

    public SessionStateMachine(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public event EventHandler<SessionSnapshot>? Changed;

    public SessionSnapshot Snapshot
    {
        get
        {
            SessionSnapshot snapshot;
            lock (_sync)
            {
                snapshot = RefreshExpiredConsent();
            }

            RaisePendingExpiry();
            return snapshot;
        }
    }

    public bool CanCapture => IsAllowed(AccessScope.ViewScreen);

    public bool CanControl => IsAllowed(AccessScope.ViewScreen | AccessScope.ControlInput);

    public bool CanShareClipboard => IsAllowed(AccessScope.ViewScreen | AccessScope.ShareClipboard);

    private bool IsAllowed(AccessScope scope)
    {
        bool allowed;
        lock (_sync)
        {
            _snapshot = RefreshExpiredConsent();
            allowed = _snapshot.State == SessionState.Connected &&
                HasActiveConsent() &&
                (_snapshot.GrantedPermissions & scope) == scope;
        }

        RaisePendingExpiry();
        return allowed;
    }

    public void Request(ConsentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        Update(current =>
        {
            if (current.State is not (SessionState.Ended or SessionState.Rejected or SessionState.Expired))
            {
                throw InvalidTransition(current.State, SessionState.Requested);
            }

            return new SessionSnapshot(
                request.SessionId,
                SessionState.Requested,
                request.Technician,
                request.RequestedPermissions,
                AccessScope.None,
                null);
        });
    }

    public void Accept(AccessScope grantedPermissions, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero || duration > MaximumConsentDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "A autorização deve durar entre zero e oito horas.");
        }

        Update(current =>
        {
            RequireState(current, SessionState.Requested);
            if (grantedPermissions is AccessScope.None ||
                (grantedPermissions & ~current.RequestedPermissions) != AccessScope.None)
            {
                throw new InvalidOperationException("As permissões concedidas devem ser um subconjunto não vazio do pedido.");
            }

            if (AccessScopeRules.RequiresMissingViewScreen(grantedPermissions))
            {
                throw new InvalidOperationException("Controle e área de transferência exigem também permissão de visualização.");
            }

            _consentStartedTimestamp = _timeProvider.GetTimestamp();
            _consentDuration = duration;
            _authorizationEnded?.Dispose();
            _authorizationEnded = new CancellationTokenSource();
            _consentTimer?.Dispose();
            _consentTimer = _timeProvider.CreateTimer(
                static state => ((SessionStateMachine)state!).ExpireConsent(),
                this,
                duration,
                Timeout.InfiniteTimeSpan);

            return current with
            {
                State = SessionState.Accepted,
                GrantedPermissions = grantedPermissions,
                ConsentExpiresAt = _timeProvider.GetUtcNow().Add(duration)
            };
        });
    }

    public void Reject() => Update(current =>
    {
        RequireState(current, SessionState.Requested);
        return ClearAuthorization(current, SessionState.Rejected);
    });

    public void BeginNegotiation() => Update(current =>
    {
        RequireActiveConsent(current, SessionState.Accepted);
        return current with { State = SessionState.Negotiating };
    });

    public void MarkConnected() => Update(current =>
    {
        RequireActiveConsent(current, SessionState.Negotiating);
        return current with { State = SessionState.Connected };
    });

    public SessionAuthorization GetAuthorization(AccessScope requiredScope)
    {
        try
        {
            return IssueAuthorization(requiredScope);
        }
        finally
        {
            RaisePendingExpiry();
        }
    }

    private SessionAuthorization IssueAuthorization(AccessScope requiredScope)
    {
        lock (_sync)
        {
            _snapshot = RefreshExpiredConsent();
            if (_snapshot.State != SessionState.Connected || !HasActiveConsent() || _authorizationEnded is null)
            {
                throw new InvalidOperationException("A sessão não possui autorização ativa.");
            }

            if (requiredScope is AccessScope.None ||
                (_snapshot.GrantedPermissions & requiredScope) != requiredScope)
            {
                throw new UnauthorizedAccessException("O escopo solicitado não foi autorizado.");
            }

            return new SessionAuthorization(
                _snapshot.SessionId,
                _snapshot.GrantedPermissions,
                _authorizationEnded.Token);
        }
    }

    public void Revoke() => Update(current =>
    {
        if (current.State is not (SessionState.Accepted or SessionState.Negotiating or SessionState.Connected))
        {
            throw InvalidTransition(current.State, SessionState.Ended);
        }

        return ClearAuthorization(current, SessionState.Ended);
    });

    public void End()
    {
        Update(current => ClearAuthorization(current, SessionState.Ended));
    }

    private void RequireActiveConsent(SessionSnapshot current, SessionState expected)
    {
        RequireState(current, expected);
        if (!HasActiveConsent())
        {
            throw new InvalidOperationException("A autorização não está ativa.");
        }
    }

    private void Update(Func<SessionSnapshot, SessionSnapshot> transition)
    {
        SessionSnapshot changed;
        try
        {
            lock (_sync)
            {
                _snapshot = RefreshExpiredConsent();
                changed = transition(_snapshot);
                _snapshot = changed;
            }
        }
        finally
        {
            RaisePendingExpiry();
        }

        Changed?.Invoke(this, changed);
    }

    private SessionSnapshot RefreshExpiredConsent()
    {
        if (_snapshot.State is SessionState.Accepted or SessionState.Negotiating or SessionState.Connected &&
            !HasActiveConsent())
        {
            _snapshot = ClearAuthorization(_snapshot, SessionState.Expired);
            ClearConsentDeadline();
            // Lazy expiry must notify exactly like the timer, or sessions would stay open.
            _pendingExpiry = _snapshot;
        }

        return _snapshot;
    }

    private SessionSnapshot ClearAuthorization(SessionSnapshot current, SessionState terminalState)
    {
        ClearConsentDeadline();
        return current with
        {
            State = terminalState,
            GrantedPermissions = AccessScope.None,
            ConsentExpiresAt = null
        };
    }

    private bool HasActiveConsent() =>
        _consentStartedTimestamp is { } started &&
        _timeProvider.GetElapsedTime(started, _timeProvider.GetTimestamp()) < _consentDuration;

    private void ClearConsentDeadline()
    {
        _consentTimer?.Dispose();
        _consentTimer = null;
        _authorizationEnded?.Cancel();
        _consentStartedTimestamp = null;
        _consentDuration = TimeSpan.Zero;
    }

    private void RaisePendingExpiry()
    {
        SessionSnapshot? pending;
        lock (_sync)
        {
            pending = _pendingExpiry;
            _pendingExpiry = null;
        }

        if (pending is not null)
        {
            Changed?.Invoke(this, pending);
        }
    }

    private void ExpireConsent()
    {
        SessionSnapshot? changed = null;
        lock (_sync)
        {
            if (_snapshot.State is SessionState.Accepted or SessionState.Negotiating or SessionState.Connected)
            {
                _snapshot = ClearAuthorization(_snapshot, SessionState.Expired);
                changed = _snapshot;
            }
        }

        if (changed is not null)
        {
            Changed?.Invoke(this, changed);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            ClearConsentDeadline();
            _authorizationEnded?.Dispose();
            _authorizationEnded = null;
        }
    }

    private static void RequireState(SessionSnapshot current, SessionState expected)
    {
        if (current.State != expected)
        {
            throw InvalidTransition(current.State, expected);
        }
    }

    private static InvalidOperationException InvalidTransition(SessionState current, SessionState requested) =>
        new($"Transição inválida de {current} para {requested}.");
}
