using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Core.Licensing;
using Ajp.Remote.Transport.Wan;

namespace Ajp.Remote.Client;

/// <summary>
/// Sign-in to the DeskLume account and the license of whoever connects (ADR 0010). The server decides the license and
/// signs it; this only checks the signature. A problem here never ends an open session: at worst it becomes Free.
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan LicenseCheckBeforeConnect = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PauseReportLimit = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LicenseTimerInterval = TimeSpan.FromMinutes(15);

    /// <summary>Set at build time (DeskLumeLicenseKey); without it, or without a server, there is no license to check.</summary>
    private static readonly LicenseVerifier? Verifier = CreateVerifier();

    private readonly FreePauseCounter _pauseCounter = new();
    private readonly FreeSessionMeter _freeMeter = new(FreePolicy.Default);
    private AccountServiceClient? _accounts;
    private FreePolicy _freePolicy = FreePolicy.Default;
    private Campaign _campaign = Campaign.Default;
    private IReadOnlyList<AccountSeat> _seats = [];
    private DispatcherTimer? _licenseTimer;
    private bool _freeRulesLoaded;
    private bool _accountBusy;

    private static bool LicensingEnabled => Server is not null && Verifier is not null;

    /// <summary>Hosts an ad button may open: the DeskLume site and the server the app talks to.</summary>
    private static string[] AllowedAdHosts => Server is null ? ["ajptech.com.br"] : ["ajptech.com.br", Server.IdnHost];

    private static LicenseVerifier? CreateVerifier()
    {
        var value = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "DeskLumeLicenseKey")?.Value;
        try
        {
            return value is { Length: > 0 } ? new LicenseVerifier(Convert.FromBase64String(value)) : null;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private DateTimeOffset EffectiveNow => LicenseClock.Effective(
        DateTimeOffset.UtcNow,
        DateTimeOffset.FromUnixTimeSeconds(_profile.Account?.HighestSeenUnixSeconds ?? 0));

    /// <summary>The stored license, if the signature is valid and it belongs to this PC's ID.</summary>
    private LicenseContent? CurrentLicense =>
        _profile.Account is { } account && Verifier is { } verifier && (_remoteId is null || _remoteId == account.DeviceId)
            ? verifier.Read(new SignedLicense(account.LicensePayload, account.LicenseSignature), account.DeviceId)
            : null;

    /// <summary>Paid use right now. Builds without a server have no plans and no pauses.</summary>
    internal bool IsPaidNow() => !LicensingEnabled || CurrentLicense?.IsPaidAt(EffectiveNow) == true;

    /// <summary>Called once the ID is online: rules of the Free plan, ads, and a fresh license.</summary>
    private void OnInternetOnlineForLicense()
    {
        if (!LicensingEnabled || _remoteId is null)
        {
            return;
        }

        _accounts ??= new AccountServiceClient(Server!, _identity);
        if (_licenseTimer is null)
        {
            _licenseTimer = new DispatcherTimer { Interval = LicenseTimerInterval };
            _licenseTimer.Tick += async (_, _) =>
            {
                try
                {
                    await RefreshLicenseIfDueAsync(limit: null);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // A license problem never closes the app; the stored license stays in use.
                }
            };
            _licenseTimer.Start();
        }

        if (!_freeRulesLoaded)
        {
            _freeRulesLoaded = true;
            _ = LoadFreeRulesAsync(_accounts);
        }

        _ = RefreshLicenseAsync(limit: null, quiet: true);
    }

    private async Task LoadFreeRulesAsync(AccountServiceClient accounts)
    {
        try
        {
            var policy = await accounts.GetFreePolicyAsync(CancellationToken.None);
            var rules = new FreePolicy(policy.Version, policy.IntervalSeconds, [.. policy.PauseSeconds ?? []], policy.ResetAfterIdleHours);
            if (rules.IsValid)
            {
                _freePolicy = rules;
                _freeMeter.Policy = rules;
            }

            var hosts = AllowedAdHosts;
            _campaign = (await accounts.GetCampaignsAsync(CancellationToken.None))
                .Where(item => item is not null)
                .Select(item => new Campaign(item.Id, item.Title, item.Body, item.ButtonText, item.TargetUrl))
                .FirstOrDefault(item => item.IsAcceptable(hosts)) ?? Campaign.Default;
        }
        catch (AccountServiceException)
        {
            // Built-in rules and ad stay in use; they are fetched again on the next start.
            _freeRulesLoaded = false;
        }

        RenderAccount();
    }

    /// <summary>Before each connection: a license past its refresh time is checked again, briefly. Offline, the stored one counts.</summary>
    private async Task RefreshLicenseIfDueAsync(TimeSpan? limit)
    {
        RememberHighestTime();
        if (CurrentLicense is { } license && !license.NeedsRefreshAt(EffectiveNow))
        {
            return;
        }

        await RefreshLicenseAsync(limit, quiet: true);
    }

    private async Task RefreshLicenseAsync(TimeSpan? limit, bool quiet)
    {
        if (_profile.Account is not { } account || _accounts is not { } accounts || _remoteId is not { } id || _accountBusy)
        {
            RenderAccount();
            return;
        }

        if (account.DeviceId != id)
        {
            // The key, and so the ID, changed: the old sign-in belongs to another identity.
            UpdateProfile(_profile with { Account = null });
            RenderAccount();
            return;
        }

        _accountBusy = true;
        using var timeout = limit is { } value ? new CancellationTokenSource(value) : new CancellationTokenSource();
        try
        {
            var answer = await accounts.VerifyAsync(id, account.Token, timeout.Token);
            StoreLicense(answer, account.Email, account.Token);
        }
        catch (AccountServiceException exception) when (exception.Failure == AccountFailure.SignedOut)
        {
            UpdateProfile(_profile with { Account = null });
            SetStatus("Este PC saiu da sua conta DeskLume (desconectado pela conta ou por outro PC). Entre de novo nas Configurações.", isError: true);
        }
        catch (AccountServiceException exception)
        {
            if (!quiet)
            {
                SetStatus(exception.Message, isError: true);
            }
        }
        catch (OperationCanceledException)
        {
            // Too slow before a connection: the stored license is used.
        }
        finally
        {
            _accountBusy = false;
            RenderAccount();
        }
    }

    /// <summary>Keeps the answer only if the signature is valid and it was issued to this PC.</summary>
    private LicenseContent StoreLicense(LicenseAnswer answer, string email, string token)
    {
        var id = _remoteId ?? throw new AccountServiceException(AccountFailure.ServerUnreachable, "Este PC ainda não está conectado à internet.");
        var license = Verifier?.Read(new SignedLicense(answer.License.Payload, answer.License.Signature), id)
            ?? throw new AccountServiceException(AccountFailure.ServerUnreachable, "A licença recebida não foi confirmada. Tente de novo.");
        var highest = LicenseClock.AfterServerAnswer(DateTimeOffset.UtcNow, license.IssuedAt);
        _seats = answer.Devices;
        UpdateProfile(_profile with
        {
            Account = new AccountLink(answer.Email ?? email, id, token, answer.License.Payload, answer.License.Signature, highest.ToUnixTimeSeconds()),
        });
        return license;
    }

    /// <summary>Saves the latest time seen now and then, so setting the clock back after closing the app does not help.</summary>
    private void RememberHighestTime()
    {
        if (_profile.Account is { } account && DateTimeOffset.UtcNow.ToUnixTimeSeconds() > account.HighestSeenUnixSeconds + 600)
        {
            UpdateProfile(_profile with { Account = account with { HighestSeenUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() } });
        }
    }

    private async void OnAccountSignInClick(object sender, RoutedEventArgs e)
    {
        var email = AccountEmailTextBox.Text.Trim();
        var password = AccountPasswordBox.Password;
        if (!LicensingEnabled)
        {
            ShowAccountMessage("Esta versão do DeskLume não tem servidor configurado.", isError: true);
            return;
        }

        if (_remoteId is not { } id || _accounts is not { } accounts)
        {
            ShowAccountMessage("Este PC precisa estar conectado à internet, com o ID na tela, para entrar na conta.", isError: true);
            return;
        }

        if (email.Length is < 3 or > 254 || !email.Contains('@', StringComparison.Ordinal) || password.Length == 0)
        {
            ShowAccountMessage("Informe o e-mail e a senha da sua conta DeskLume.", isError: true);
            return;
        }

        if (_accountBusy)
        {
            return;
        }

        _accountBusy = true;
        AccountSignInButton.IsEnabled = false;
        ShowAccountMessage("Entrando…", isError: false);
        try
        {
            var answer = await accounts.ActivateAsync(id, email, password, CancellationToken.None);
            AccountPasswordBox.Clear();
            var license = StoreLicense(answer, email, answer.Token!);
            ShowAccountMessage(license.Status == LicenseStatus.DeviceLimit
                ? "Você entrou, mas todos os PCs da assinatura estão em uso. Desconecte um deles abaixo."
                : "Pronto. Este PC está na sua conta.", isError: license.Status == LicenseStatus.DeviceLimit);
        }
        catch (AccountServiceException exception)
        {
            ShowAccountMessage(exception.Message, isError: true);
        }
        finally
        {
            _accountBusy = false;
            AccountSignInButton.IsEnabled = true;
            RenderAccount();
        }
    }

    private async void OnAccountRefreshClick(object sender, RoutedEventArgs e)
    {
        ShowAccountMessage("Conferindo a licença…", isError: false);
        await RefreshLicenseAsync(limit: null, quiet: false);
        ShowAccountMessage(string.Empty, isError: false);
    }

    private async void OnAccountSignOutClick(object sender, RoutedEventArgs e)
    {
        if (_profile.Account is not { } account)
        {
            return;
        }

        if (MessageBox.Show(this, "Sair da conta neste PC? Ele libera a vaga e volta ao plano Free.", "DeskLume",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        await ReleaseSeatAsync(account, account.DeviceId);
    }

    private async void OnSeatReleaseClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string target || _profile.Account is not { } account)
        {
            return;
        }

        if (MessageBox.Show(this, $"Desconectar o PC {RemoteId.Format(target)} da sua conta? Ele volta ao plano Free e este PC pode ocupar a vaga.",
                "DeskLume", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        await ReleaseSeatAsync(account, target);
    }

    /// <summary>The seat is only freed on the server; offline, nothing changes, so a seat is never lost silently.</summary>
    private async Task ReleaseSeatAsync(AccountLink account, string target)
    {
        if (_accounts is not { } accounts || _remoteId is not { } id || _accountBusy)
        {
            ShowAccountMessage("Sem conexão com o servidor do DeskLume. Tente de novo quando o ID aparecer na tela.", isError: true);
            return;
        }

        _accountBusy = true;
        try
        {
            var answer = await accounts.ReleaseAsync(id, account.Token, target, CancellationToken.None);
            if (answer is null)
            {
                SignOutLocally();
                ShowAccountMessage("Você saiu da conta neste PC.", isError: false);
            }
            else
            {
                var license = StoreLicense(answer, account.Email, account.Token);
                ShowAccountMessage(license.Status == LicenseStatus.Active ? "PC desconectado. Este PC agora ocupa uma vaga." : "PC desconectado.", isError: false);
            }
        }
        catch (AccountServiceException exception) when (exception.Failure == AccountFailure.SignedOut)
        {
            SignOutLocally();
            ShowAccountMessage("Este PC já tinha saído da conta.", isError: false);
        }
        catch (AccountServiceException exception)
        {
            ShowAccountMessage(exception.Message, isError: true);
        }
        finally
        {
            _accountBusy = false;
            RenderAccount();
        }
    }

    private void SignOutLocally()
    {
        _seats = [];
        UpdateProfile(_profile with { Account = null });
    }

    private void OnOpenAccountPageClick(object sender, RoutedEventArgs e)
    {
        if (Server is not null)
        {
            OpenInBrowser(new Uri(Server, "/conta"));
        }
    }

    /// <summary>Only https addresses are opened, in the user's browser; nothing remote runs inside the app.</summary>
    internal static void OpenInBrowser(Uri address)
    {
        if (address.Scheme != Uri.UriSchemeHttps && !(address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }

    /// <summary>Starts a Free pause: the server says how long, counting across restarts; offline, the local count is used.</summary>
    internal async Task<TimeSpan> StartFreePauseAsync()
    {
        var local = _pauseCounter.Next(DateTimeOffset.UtcNow, _freePolicy);
        if (_accounts is { } accounts && _remoteId is { } id)
        {
            using var timeout = new CancellationTokenSource(PauseReportLimit);
            try
            {
                var (number, seconds) = await accounts.ReportPauseAsync(id, timeout.Token);
                _pauseCounter.Confirm(number);
                return TimeSpan.FromSeconds(seconds);
            }
            catch (Exception exception) when (exception is AccountServiceException or OperationCanceledException)
            {
            }
        }

        return _freePolicy.PauseLength(local);
    }

    private FreePlanGate? CreateFreeGate() => LicensingEnabled
        ? new FreePlanGate(IsPaidNow, _freeMeter, () => _campaign, () => AllowedAdHosts, StartFreePauseAsync)
        : null;

    private void ShowAccountMessage(string text, bool isError)
    {
        AccountMessageText.Text = text;
        AccountMessageText.Foreground = (System.Windows.Media.Brush)FindResource(isError ? "Danger" : "Muted");
        AccountMessageText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderAccount()
    {
        var license = CurrentLicense;
        var now = EffectiveNow;
        var paid = license?.IsPaidAt(now) == true;
        PlanBadgeText.Visibility = LicensingEnabled ? Visibility.Visible : Visibility.Collapsed;
        PlanBadgeText.Text = paid ? $"Plano {PlanName(license!.Plan)}" : "Plano Free";
        PlanBadgeText.ToolTip = paid ? null : $"Pausas com anúncio a cada {FreeInterval} de sessão. Assine para usar sem pausas.";

        var signedIn = _profile.Account is not null;
        AccountSignedOutPanel.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        AccountSignedInPanel.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        if (!signedIn)
        {
            return;
        }

        AccountEmailText.Text = _profile.Account!.Email;
        AccountPlanText.Text = DescribeLicense(license, now);
        var showSeats = license is { Status: LicenseStatus.Active or LicenseStatus.DeviceLimit } && _seats.Count > 0;
        AccountSeatsPanel.Visibility = showSeats ? Visibility.Visible : Visibility.Collapsed;
        AccountSeatsList.ItemsSource = _seats.Select(seat => new SeatRow(
            seat.DeviceId,
            seat.DeviceId == _remoteId ? $"{RemoteId.Format(seat.DeviceId)} (este PC)" : RemoteId.Format(seat.DeviceId),
            $"Usado em {DateTimeOffset.FromUnixTimeSeconds(seat.LastSeenAt).ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.GetCultureInfo("pt-BR"))}",
            seat.DeviceId == _remoteId ? Visibility.Collapsed : Visibility.Visible)).ToList();
        AccountBuyMoreButton.Visibility = license?.Status is LicenseStatus.DeviceLimit or LicenseStatus.Expired or LicenseStatus.Free
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private string FreeInterval => _freePolicy.IntervalSeconds % 60 == 0
        ? (_freePolicy.IntervalSeconds / 60 == 1 ? "1 minuto" : $"{_freePolicy.IntervalSeconds / 60} minutos")
        : $"{_freePolicy.IntervalSeconds} segundos";

    private string DescribeLicense(LicenseContent? license, DateTimeOffset now)
    {
        var culture = CultureInfo.GetCultureInfo("pt-BR");
        string Date(DateTimeOffset value) => value.ToLocalTime().ToString("dd/MM/yyyy", culture);
        return license switch
        {
            null => "Não foi possível conferir a licença deste PC. Clique em \"Atualizar\".",
            { Status: LicenseStatus.Free } => $"Plano Free: pausas com anúncio a cada {FreeInterval} de sessão. Assine para usar sem pausas.",
            { Status: LicenseStatus.Expired } => $"Sua assinatura venceu em {Date(license.LicenseExpiresAt)}. Renove para voltar a usar sem pausas.",
            { Status: LicenseStatus.DeviceLimit } =>
                $"Todos os {license.DeviceLimit} PCs da sua assinatura estão em uso. Desconecte um deles abaixo ou compre mais vagas. Até lá, este PC usa o plano Free.",
            _ when now >= license.GraceUntil =>
                "A licença não é confirmada há mais de 7 dias. Conecte este PC à internet; até lá vale o plano Free.",
            _ when now >= license.LicenseExpiresAt => $"Sua assinatura venceu em {Date(license.LicenseExpiresAt)}.",
            _ => $"Plano {PlanName(license.Plan)} ativo até {Date(license.LicenseExpiresAt)} · {license.DevicesInUse} de {license.DeviceLimit} PCs em uso.",
        };
    }

    private static string PlanName(string? plan) => plan switch
    {
        "monthly" => "Mensal",
        "annual" => "Anual",
        _ => "pago",
    };

    private sealed record SeatRow(string DeviceId, string Name, string Detail, Visibility CanRelease);
}

/// <summary>What the viewer needs to run the Free pauses; it asks again at each pause, so signing in mid-session counts.</summary>
internal sealed record FreePlanGate(
    Func<bool> IsPaid,
    FreeSessionMeter Meter,
    Func<Campaign> Campaign,
    Func<IReadOnlyCollection<string>> AllowedHosts,
    Func<Task<TimeSpan>> StartPause);
