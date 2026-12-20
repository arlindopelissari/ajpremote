using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Core.Sessions;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport.Wan;

namespace Ajp.Remote.Client;

/// <summary>
/// Always-on-top consent request that becomes the session indicator after acceptance. Closing it
/// refuses the request or ends the session, so access never continues without this window.
/// </summary>
public partial class IncomingSessionWindow : Window
{
    private readonly TaskCompletionSource<ConsentDecision> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<ValueTask> _endSession;
    private readonly Action<bool> _controlAllowedChanged;
    private bool _ended;
    private string _grantedText = "";

    public IncomingSessionWindow(ConsentRequest request, string? contactName, string? fingerprint, string? remoteId, Func<ValueTask> endSession,
        Action<bool> controlAllowedChanged)
    {
        ArgumentNullException.ThrowIfNull(request);
        _endSession = endSession;
        _controlAllowedChanged = controlAllowedChanged;
        InitializeComponent();
        // The contact name came with the key this user authorized; the claimed name is only declared.
        PeerText.Text = contactName ?? request.Technician.DisplayName;
        ClaimText.Text = $"Identifica-se como {request.Technician.DisplayName}, {request.Technician.Organization}";
        if (remoteId is not null)
        {
            ClaimText.Text = $"ID {RemoteId.Format(remoteId)}" + (contactName is null
                ? ". Você nunca se conectou a este PC. O nome foi digitado por quem pede e pode ser falso."
                : $", que se identifica como {request.Technician.DisplayName}.");
            WarningText.Visibility = Visibility.Visible;
        }

        FingerprintText.Text = fingerprint ?? "—";
        AllowControlCheckBox.Visibility = request.RequestedPermissions.HasFlag(AccessScope.ControlInput)
            ? Visibility.Visible
            : Visibility.Collapsed;
        AllowClipboardCheckBox.Visibility = request.RequestedPermissions.HasFlag(AccessScope.ShareClipboard)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public Task<ConsentDecision> Decision => _decision.Task;

    public void Render(SessionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.State == SessionState.Connected)
        {
            Title = "DeskLume — Acesso em andamento";
            HeaderText.Text = "Sua tela está sendo vista";
            HeaderBorder.Background = (Brush)FindResource("Danger");
            // Only within what was granted: the box can pause control, never add it.
            LiveControlCheckBox.Visibility = snapshot.GrantedPermissions.HasFlag(AccessScope.ControlInput)
                ? Visibility.Visible
                : Visibility.Collapsed;
            _grantedText = LanSessionMessages.DescribeScope(snapshot.GrantedPermissions)
                + (snapshot.ConsentExpiresAt is { } expires ? $", até {expires.ToLocalTime():HH:mm}." : ".");
            ShowGrantedText();
        }
    }

    public void ShowInputBlocked() =>
        StateText.Text = "O Windows bloqueou um comando. Janelas abertas como administrador só podem ser controladas por você.";

    public void CloseForEndedSession()
    {
        _ended = true;
        Close();
    }

    private void OnAcceptClick(object sender, RoutedEventArgs e)
    {
        var scope = AccessScope.ViewScreen;
        if (AllowControlCheckBox.Visibility == Visibility.Visible && AllowControlCheckBox.IsChecked == true)
        {
            scope |= AccessScope.ControlInput;
        }

        if (AllowClipboardCheckBox.Visibility == Visibility.Visible && AllowClipboardCheckBox.IsChecked == true)
        {
            scope |= AccessScope.ShareClipboard;
        }

        var minutes = DurationComboBox.SelectedItem is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out var value) ? value : 30;
        PermissionsPanel.Visibility = Visibility.Collapsed;
        WarningText.Visibility = Visibility.Collapsed;
        DecisionPanel.Visibility = Visibility.Collapsed;
        EndButton.Visibility = Visibility.Visible;
        StateText.Text = "Abrindo a conexão segura…";
        _decision.TrySetResult(ConsentDecision.Accept(scope, TimeSpan.FromMinutes(minutes)));
    }

    private void OnLiveControlChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
        {
            // Raised by IsChecked="True" while the window is still being built; the other controls do not exist yet.
            return;
        }

        _controlAllowedChanged(LiveControlCheckBox.IsChecked == true);
        ShowGrantedText();
    }

    private void ShowGrantedText() =>
        StateText.Text = LiveControlCheckBox.Visibility == Visibility.Visible && LiveControlCheckBox.IsChecked != true
            ? "Mouse e teclado bloqueados por você. A pessoa continua vendo a tela."
            : _grantedText;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_ended)
        {
            _ended = true;
            if (!_decision.TrySetResult(ConsentDecision.Reject()))
            {
                _ = _endSession().AsTask();
            }
        }

        base.OnClosing(e);
    }
}
