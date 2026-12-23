using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using Ajp.Remote.Core.Licensing;

namespace Ajp.Remote.Client;

/// <summary>
/// Free plan pauses (ADR 0010): after each few minutes of session the remote screen is covered by an ad drawn by the app
/// and commands stop until the count ends. The session stays open and "Encerrar" always works. Only the side that
/// connects is paused; the accessed PC is never blocked.
/// </summary>
public partial class ViewerWindow
{
    private static readonly TimeSpan FreeTick = TimeSpan.FromSeconds(1);
    private readonly Stopwatch _freeClock = new();
    private FreePlanGate? _freePlan;
    private DispatcherTimer? _freeTimer;
    private TimeSpan _lastFreeTick;
    private bool _freePaused;
    private TimeSpan? _pauseEndsAt;
    private Uri? _adTarget;

    private void StartFreePlan(FreePlanGate? freePlan)
    {
        if (freePlan is null)
        {
            return;
        }

        _freePlan = freePlan;
        _freeClock.Start();
        _freeTimer = new DispatcherTimer(FreeTick, DispatcherPriority.Normal, OnFreeTick, Dispatcher);
        _freeTimer.Start();
    }

    private void OnFreeTick(object? sender, EventArgs e)
    {
        if (_freePlan is not { } plan)
        {
            return;
        }

        var now = _freeClock.Elapsed;
        var elapsed = now - _lastFreeTick;
        _lastFreeTick = now;
        if (_freePaused)
        {
            if (_pauseEndsAt is { } end)
            {
                var left = end - now;
                if (left <= TimeSpan.Zero)
                {
                    EndFreePause();
                }
                else
                {
                    PauseCountdownText.Text = $"A sessão volta em {Math.Ceiling(left.TotalSeconds).ToString(CultureInfo.InvariantCulture)} s";
                }
            }

            return;
        }

        // Only time with the remote screen open counts; a paid license (even one gained mid-session) has no pauses.
        if (!plan.IsPaid() && plan.Meter.Add(elapsed))
        {
            _ = BeginFreePauseAsync(plan);
        }
    }

    private async Task BeginFreePauseAsync(FreePlanGate plan)
    {
        _freePaused = true;
        _pauseEndsAt = null;
        var started = _freeClock.Elapsed;
        // Never let a problem here end the session or leave the pause on: at worst the shortest pause is used.
        var length = FreePolicy.Default.PauseLength(1);
        try
        {
            ReleaseHeld();
            var hosts = plan.AllowedHosts();
            var campaign = plan.Campaign() is { } chosen && chosen.IsAcceptable(hosts) ? chosen : Campaign.Default;
            AdTitleText.Text = campaign.Title;
            AdBodyText.Text = campaign.Body;
            _adTarget = campaign.TryGetTarget(hosts);
            AdButton.Content = campaign.ButtonText;
            AdButton.Visibility = _adTarget is not null && campaign.ButtonText is not null ? Visibility.Visible : Visibility.Collapsed;
            PauseCountdownText.Text = "Aguarde…";
            FreePauseOverlay.Visibility = Visibility.Visible;
            length = await plan.StartPause();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
        finally
        {
            _pauseEndsAt = started + length;
        }
    }

    private void EndFreePause()
    {
        FreePauseOverlay.Visibility = Visibility.Collapsed;
        _freePaused = false;
        _pauseEndsAt = null;
        ScreenArea.Focus();
    }

    private void OnAdClick(object sender, RoutedEventArgs e)
    {
        if (_adTarget is { } target)
        {
            MainWindow.OpenInBrowser(target);
        }
    }
}
