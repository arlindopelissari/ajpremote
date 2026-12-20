using Ajp.Remote.Protocol;

namespace Ajp.Remote.Core.Sessions;

public sealed record ConsentRequest(
    Guid SessionId,
    TechnicianIdentity Technician,
    AccessScope RequestedPermissions)
{
    public ConsentRequest Validate()
    {
        if (SessionId == Guid.Empty)
        {
            throw new ArgumentException("A sessão deve possuir um identificador válido.", nameof(SessionId));
        }

        Technician.Validate();

        if (RequestedPermissions is AccessScope.None ||
            AccessScopeRules.HasUnknownFlags(RequestedPermissions))
        {
            throw new ArgumentOutOfRangeException(nameof(RequestedPermissions));
        }

        if (AccessScopeRules.RequiresMissingViewScreen(RequestedPermissions))
        {
            throw new InvalidOperationException("Controle e área de transferência exigem também permissão de visualização.");
        }

        return this;
    }
}
