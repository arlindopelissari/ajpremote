using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Client;

/// <summary>
/// Single portable app: reaches other PCs (Outgoing) and, after explicit opt-in, receives requests
/// (Incoming). Peers are always verified by key; an address alone is never trusted.
/// </summary>
public partial class MainWindow : Window, IDisposable
{
    private const int DefaultPort = 47950;
    private readonly ProfileStore _store;
    private readonly LanLocalIdentity _identity;
    private LocalProfile _profile;
    private bool _remember;
    private bool _startsWithWindows;
    private bool _shutdownComplete;
    private bool _disposed;

    internal MainWindow(ProfileStore store)
    {
        _store = store;
        InitializeComponent();
        VersionText.Text = AppVersion.Display;
        var stored = _store.Load(out var isBlocked);
        if (stored is not null && TryCreateIdentity(stored.PrivateKey) is { } identity)
        {
            _remember = true;
            _profile = stored;
            _identity = identity;
        }
        else
        {
            var key = LanLocalIdentity.GeneratePrivateKey();
            _profile = new LocalProfile(key, Environment.UserName, Environment.UserDomainName, DefaultPort, []);
            _identity = LanLocalIdentity.CreateFromPrivateKey("ajp-remote", key);
            _remember = !isBlocked && _store.TrySave(_profile);
            if (!_remember)
            {
                SetStatus("Não foi possível ler ou gravar o ID neste PC. Este é temporário; feche e abra o DeskLume de novo.", isError: true);
            }
        }

        FingerprintTextBox.Text = _identity.Fingerprint.ToString();
        foreach (var contact in _profile.Contacts.Where(contact => contact.MayRequestAccess))
        {
            _pins.TrustForProcessLifetime(LanPeerRole.Operator, contact.ParseFingerprint());
        }

        RenderContacts();
        RenderRemoteId(null);
        RenderAccount();
        LanExpander.IsExpanded = Server is null;
        _startsWithWindows = StartupRegistration.IsEnabled;
        StartWithWindowsCheckBox.IsChecked = _startsWithWindows;
        if (_startsWithWindows)
        {
            // Opening a newer download updates the installed copy.
            StartupRegistration.TryEnable();
        }

        CreateTray();
    }

    private static LanLocalIdentity? TryCreateIdentity(byte[] key)
    {
        try
        {
            return LanLocalIdentity.CreateFromPrivateKey("ajp-remote", key);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private void SetStatus(string text, bool isError = false, bool isBusy = false)
    {
        StatusText.Text = text;
        StatusDot.Fill = isError ? (Brush)FindResource("Danger") : isBusy ? Brushes.Orange : (Brush)FindResource("Success");
    }

    private void UpdateProfile(LocalProfile profile)
    {
        _profile = profile;
        RenderContacts();
        if (_remember && !_store.TrySave(profile))
        {
            SetStatus("Não foi possível guardar o perfil neste PC.", isError: true);
        }
    }

    private void RenderContacts()
    {
        ContactsList.ItemsSource = _profile.Contacts;
        NoContactsText.Visibility = _profile.Contacts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnCopyCodeClick(object sender, RoutedEventArgs e)
    {
        var host = LanLocalAddresses.GetPreferredAddress()?.ToString() ?? Environment.MachineName;
        var code = new LanAccessCode(Environment.MachineName, host, _profile.Port, _identity.Fingerprint);
        try
        {
            Clipboard.SetText(code.ToString());
            SetStatus("Código copiado. Envie por um canal em que você reconheça a pessoa.");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            SetStatus("A área de transferência está em uso. Tente copiar de novo.", isError: true);
        }
    }

    private void OnAuthorizeClick(object sender, RoutedEventArgs e)
    {
        if (!TryReadCode(AuthorizeCodeTextBox.Text, out var code))
        {
            return;
        }

        _pins.TrustForProcessLifetime(LanPeerRole.Operator, code.Fingerprint);
        AuthorizeCodeTextBox.Clear();
        SetStatus($"{code.Name} agora pode pedir acesso a este PC.");
        UpdateProfile(_profile.WithContact(code, grantIncoming: true));
    }

    private bool TryReadCode(string text, [NotNullWhen(true)] out LanAccessCode? code)
    {
        if (!LanAccessCode.TryParse(text, out code) || code is null)
        {
            SetStatus("Código inválido. Peça à pessoa para usar \"Copiar código da rede local\".", isError: true);
            return false;
        }

        if (code.Fingerprint.Equals(_identity.Fingerprint))
        {
            SetStatus("Esse é o código deste PC. Cole o código do outro.", isError: true);
            return false;
        }

        return true;
    }

    private static LanContact? ContactOf(object sender) => (sender as FrameworkElement)?.DataContext as LanContact;

    private void OnContactConnectClick(object sender, RoutedEventArgs e)
    {
        if (ContactOf(sender) is { } contact)
        {
            Connect(contact);
        }
    }

    private void OnContactPermissionClick(object sender, RoutedEventArgs e)
    {
        if (ContactOf(sender) is not { } contact)
        {
            return;
        }

        var updated = contact with { MayRequestAccess = !contact.MayRequestAccess };
        if (updated.MayRequestAccess)
        {
            _pins.TrustForProcessLifetime(LanPeerRole.Operator, contact.ParseFingerprint());
        }
        else
        {
            RevokeIncoming(contact);
        }

        UpdateProfile(_profile with { Contacts = [.. _profile.Contacts.Select(item => item == contact ? updated : item)] });
    }

    private void OnContactRemoveClick(object sender, RoutedEventArgs e)
    {
        if (ContactOf(sender) is { } contact)
        {
            RevokeIncoming(contact);
            UpdateProfile(_profile with { Contacts = [.. _profile.Contacts.Where(item => item != contact)] });
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        var open = SettingsPanel.Visibility != Visibility.Visible;
        SettingsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ContactsPanel.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        DisplayNameTextBox.Text = _profile.DisplayName;
        OrganizationTextBox.Text = _profile.Organization;
        PortTextBox.Text = _profile.Port.ToString(CultureInfo.InvariantCulture);
        InternetCheckBox.IsChecked = _profile.UseInternet;
        InternetCheckBox.IsEnabled = Server is not null;
        var preferences = _profile.EffectivePreferences;
        SoundOnRequestCheckBox.IsChecked = preferences.SoundOnRequest;
        LockOnEndCheckBox.IsChecked = preferences.LockOnSessionEnd;
        IdleComboBox.ItemsSource = AppPreferences.IdleChoices.Select(minutes => new ComboBoxItem
        {
            Content = minutes == 0 ? "Nunca" : $"{minutes} minutos",
            Tag = minutes,
        }).ToList();
        IdleComboBox.SelectedIndex = Math.Max(0, AppPreferences.IdleChoices.ToList().IndexOf(preferences.IdleMinutes));
        ScaleFitRadio.IsChecked = preferences.Scaling == ViewerScaling.Fit;
        ScaleOriginalRadio.IsChecked = preferences.Scaling == ViewerScaling.Original;
        ScaleStretchRadio.IsChecked = preferences.Scaling == ViewerScaling.Stretch;
        StartFullScreenCheckBox.IsChecked = preferences.StartViewerFullScreen;
        ShowAccountMessage(string.Empty, isError: false);
        RenderAccount();
    }

    private void OnSettingsSectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AboutSection is null)
        {
            // Raised while the window is still being built.
            return;
        }

        StackPanel[] sections = [GeneralSection, ConnectionSection, AccessSection, DisplaySection, AccountSection, AboutSection];
        for (var index = 0; index < sections.Length; index++)
        {
            sections[index].Visibility = index == SettingsNav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private AppPreferences ReadPreferences() => new(
        ScaleOriginalRadio.IsChecked == true ? ViewerScaling.Original
            : ScaleStretchRadio.IsChecked == true ? ViewerScaling.Stretch
            : ViewerScaling.Fit,
        StartFullScreenCheckBox.IsChecked == true,
        SoundOnRequestCheckBox.IsChecked == true,
        IdleComboBox.SelectedItem is ComboBoxItem { Tag: int minutes } ? minutes : 0,
        LockOnEndCheckBox.IsChecked == true);

    private async void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        var name = DisplayNameTextBox.Text.Trim();
        var organization = OrganizationTextBox.Text.Trim();
        if (name.Length == 0 || organization.Length == 0 || name.Any(char.IsControl) || organization.Any(char.IsControl))
        {
            SettingsNav.SelectedIndex = 0;
            SetStatus("Informe seu nome e a organização.", isError: true);
            return;
        }

        if (!int.TryParse(PortTextBox.Text.Trim(), out var port) || port is < 1024 or > 65535)
        {
            SettingsNav.SelectedIndex = 1;
            SetStatus("Informe uma porta entre 1024 e 65535.", isError: true);
            return;
        }

        if (port != _profile.Port && IsListening)
        {
            SetStatus("Desligue \"Permitir pedidos pela rede local\" antes de mudar a porta.", isError: true);
            return;
        }

        var useInternet = InternetCheckBox.IsChecked == true;
        var restartInternet = useInternet != _profile.UseInternet;
        // Read before closing: closing the panel reloads its fields from the saved profile.
        var preferences = ReadPreferences();
        OnSettingsClick(sender, e);
        SetStatus("Configurações salvas.");
        UpdateProfile(_profile with
        {
            DisplayName = name,
            Organization = organization,
            Port = port,
            UseInternet = useInternet,
            Preferences = preferences,
        });
        if (restartInternet)
        {
            await StopInternetAsync();
            StartInternet();
        }
    }

    private void OnRemoteAddressChanged(object sender, TextChangedEventArgs e) =>
        RemoteAddressHint.Visibility = RemoteAddressTextBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnRemoteAddressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnConnectClick(sender, e);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_startsWithWindows && !_exitRequested)
        {
            // The PC must stay reachable; the icon next to the clock shows it and offers "Sair".
            e.Cancel = true;
            HideToTray();
            return;
        }

        if (!_shutdownComplete && (IsListening || _outgoingTask is not null || _internetTask is not null))
        {
            // Notify the other side before the process exits.
            e.Cancel = true;
            if (IsEnabled)
            {
                IsEnabled = false;
                _ = ShutdownAndCloseAsync();
            }

            return;
        }

        base.OnClosing(e);
    }

    private async Task ShutdownAndCloseAsync()
    {
        try
        {
            await Task.WhenAll(StopOutgoingAsync(), StopListeningAsync(), StopInternetAsync());
        }
        finally
        {
            _shutdownComplete = true;
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Dispose();
        base.OnClosed(e);
        Application.Current.Shutdown();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tray?.Dispose();
        _listenerCancellation?.Cancel();
        _outgoingCancellation?.Cancel();
        _internetCancellation?.Cancel();
        _relay?.Dispose();
        _licenseTimer?.Stop();
        _accounts?.Dispose();
        _identity.Dispose();
        GC.SuppressFinalize(this);
    }
}
