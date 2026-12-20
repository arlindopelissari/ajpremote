namespace Ajp.Remote.Protocol;

/// <summary>Single definition of which permission combinations may be requested or granted.</summary>
public static class AccessScopeRules
{
    public const AccessScope Known = AccessScope.ViewScreen | AccessScope.ControlInput | AccessScope.ShareClipboard;

    public static bool HasUnknownFlags(AccessScope scope) => (scope & ~Known) != AccessScope.None;

    /// <summary>Control and clipboard only exist on top of a visible screen session.</summary>
    public static bool RequiresMissingViewScreen(AccessScope scope) =>
        scope != AccessScope.None && !scope.HasFlag(AccessScope.ViewScreen);
}
