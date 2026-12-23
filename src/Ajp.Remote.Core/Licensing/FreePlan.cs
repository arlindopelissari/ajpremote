namespace Ajp.Remote.Core.Licensing;

/// <summary>Rules of the Free plan, as published by the server (GET /v1/free-policy).</summary>
public sealed record FreePolicy(int Version, int IntervalSeconds, IReadOnlyList<int> PauseSeconds, int ResetAfterIdleHours)
{
    /// <summary>Used until the server answers, and whenever it sends something invalid.</summary>
    public static FreePolicy Default { get; } = new(1, 300, [10, 20, 30, 50, 180, 360], 24);

    public bool IsValid =>
        IntervalSeconds is >= 60 and <= 86_400 && PauseSeconds is { Count: >= 1 and <= 20 } &&
        PauseSeconds.All(seconds => seconds is >= 1 and <= 3_600) && ResetAfterIdleHours is >= 1 and <= 720;

    /// <summary>Length of a pause; after the last step the last length repeats.</summary>
    public TimeSpan PauseLength(int pauseNumber) =>
        TimeSpan.FromSeconds(PauseSeconds[Math.Clamp(pauseNumber, 1, PauseSeconds.Count) - 1]);
}

/// <summary>
/// Counts pauses on this PC when the server cannot be reached. The server keeps the real count; its answer replaces
/// this one, so an app that is reopened does not start the sequence over.
/// </summary>
public sealed class FreePauseCounter
{
    private DateTimeOffset? _lastPause;

    public int Count { get; private set; }

    /// <summary>Starts a pause and returns its number.</summary>
    public int Next(DateTimeOffset now, FreePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        Count = _lastPause is { } last && now - last < TimeSpan.FromHours(policy.ResetAfterIdleHours) ? Count + 1 : 1;
        _lastPause = now;
        return Count;
    }

    /// <summary>The server's count for the pause just started.</summary>
    public void Confirm(int pauseNumber) => Count = Math.Max(1, pauseNumber);
}

/// <summary>Time of session use since the last pause. It does not advance without a session or during a pause.</summary>
public sealed class FreeSessionMeter(FreePolicy policy)
{
    private TimeSpan _used;

    public FreePolicy Policy { get; set; } = policy ?? throw new ArgumentNullException(nameof(policy));

    /// <summary>Adds use and returns true when a pause is due; the count then starts again.</summary>
    public bool Add(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero)
        {
            return false;
        }

        _used += elapsed;
        if (_used < TimeSpan.FromSeconds(Policy.IntervalSeconds))
        {
            return false;
        }

        _used = TimeSpan.Zero;
        return true;
    }
}

/// <summary>An ad shown during Free pauses. The app draws it itself: only text and a button that opens an https address.</summary>
public sealed record Campaign(string Id, string Title, string Body, string? ButtonText, string? TargetUrl)
{
    /// <summary>Built into the app, so a pause always has something to show.</summary>
    public static Campaign Default { get; } = new(
        "desklume-sem-pausas",
        "Use o DeskLume sem pausas",
        "Assine um plano e conecte aos seus clientes sem interrupções e sem anúncios.",
        "Ver planos",
        "https://remote.ajptech.com.br/conta");

    /// <summary>
    /// Accepts only short plain text and, when there is a button, an https address on one of <paramref name="allowedHosts"/>
    /// (or a subdomain of one).
    /// </summary>
    public bool IsAcceptable(IReadOnlyCollection<string> allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        if (!IsPlain(Id, 1, 100) || !IsPlain(Title, 1, 80) || !IsPlain(Body, 1, 240))
        {
            return false;
        }

        if (ButtonText is null && TargetUrl is null)
        {
            return true;
        }

        return IsPlain(ButtonText, 1, 30) && TryGetTarget(allowedHosts) is not null;
    }

    /// <summary>The address the button opens, or null when it is not allowed.</summary>
    public Uri? TryGetTarget(IReadOnlyCollection<string> allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        if (TargetUrl is not { Length: <= 300 } text || !Uri.TryCreate(text, UriKind.Absolute, out var target) ||
            target.Scheme != Uri.UriSchemeHttps || target.UserInfo.Length != 0 || !target.IsDefaultPort)
        {
            return null;
        }

        var host = target.IdnHost;
        return allowedHosts.Any(allowed => host.Equals(allowed, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase))
            ? target
            : null;
    }

    private static bool IsPlain(string? text, int minimum, int maximum) =>
        text is not null && text.Trim().Length >= minimum && text.Length <= maximum &&
        !text.Any(character => char.IsControl(character) && character != '\n');
}
