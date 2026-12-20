using Ajp.Remote.Protocol;

namespace Ajp.Remote.Core.Sessions;

/// <summary>A revocable capability issued only for an actively consented session.</summary>
public sealed class SessionAuthorization
{
    internal SessionAuthorization(Guid sessionId, AccessScope grantedScope, CancellationToken ended)
    {
        SessionId = sessionId;
        GrantedScope = grantedScope;
        Ended = ended;
    }

    public Guid SessionId { get; }

    public AccessScope GrantedScope { get; }

    public CancellationToken Ended { get; }

    public void EnsureActive(AccessScope requiredScope)
    {
        Ended.ThrowIfCancellationRequested();
        if (requiredScope is AccessScope.None || (GrantedScope & requiredScope) != requiredScope)
        {
            throw new UnauthorizedAccessException("A autorização não contém o escopo solicitado.");
        }
    }
}
