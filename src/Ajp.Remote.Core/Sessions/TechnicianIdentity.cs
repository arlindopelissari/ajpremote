using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Core.Sessions;

public sealed record TechnicianIdentity
{
    private TechnicianIdentity(string subjectId, string displayName, string organization)
    {
        SubjectId = subjectId;
        DisplayName = displayName;
        Organization = organization;
    }

    public string SubjectId { get; }

    public string DisplayName { get; }

    public string Organization { get; }

    public static TechnicianIdentity FromVerifiedLanPeer(VerifiedLanPeerIdentity peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        if (peer.Role != LanPeerRole.Operator)
        {
            throw new InvalidOperationException("A identidade LAN autenticada não pertence a um operador.");
        }

        return new TechnicianIdentity(peer.SubjectId, peer.DisplayName, peer.Organization).Validate();
    }

    internal static TechnicianIdentity CreateVerifiedForTesting(
        string subjectId,
        string displayName,
        string organization) =>
        new TechnicianIdentity(subjectId, displayName, organization).Validate();

    public TechnicianIdentity Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(SubjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(DisplayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(Organization);
        return this;
    }
}
