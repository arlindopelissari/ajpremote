using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Protocol;

namespace Ajp.Remote.Input.Windows;

/// <summary>Applies authorized input locally. Every call re-checks the revocable control authorization.</summary>
public interface IRemoteInputSink
{
    /// <summary>Returns false when Windows refused the event (for example, an elevated window has focus).</summary>
    bool Apply(SessionAuthorization authorization, RemoteInputEvent input);

    /// <summary>Releases every key and button still held by the remote side. Safe to call after revocation.</summary>
    void ReleaseAll();
}
