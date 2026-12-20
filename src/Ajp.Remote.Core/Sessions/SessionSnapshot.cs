using Ajp.Remote.Protocol;

namespace Ajp.Remote.Core.Sessions;

public sealed record SessionSnapshot(
    Guid SessionId,
    SessionState State,
    TechnicianIdentity? Technician,
    AccessScope RequestedPermissions,
    AccessScope GrantedPermissions,
    DateTimeOffset? ConsentExpiresAt);
