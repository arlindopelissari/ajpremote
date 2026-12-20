using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Protocol;
using Ajp.Remote.Transport;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.OperatorApp;

/// <summary>
/// Technician. Connects only to the client key the technician entered (TLS pin), presents its own
/// key for the client's pin, and sends input only inside the scope the client granted.
/// </summary>
public partial class MainWindow : Window, IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly LanLocalIdentity _identity = LanLocalIdentity.CreateTemporary("ajp-remote-operator");
    private CancellationTokenSource? _sessionCancellation;
    private LanOperatorSession? _session;
    private Task? _sessionTask;
    private ViewerWindow? _viewer;
    private string _clientName = string.Empty;
    private long _testCommands;
    private bool _shutdownComplete;
    private bool _disposed;

    public MainWindow()
    {
        InitializeComponent();
        LocalFingerprintTextBox.Text = _identity.Fingerprint.ToString();
        OperatorNameTextBox.Text = Environment.UserName;
        OrganizationTextBox.Text = Environment.UserDomainName;
    }

    private void OnConnectLanClick(object sender, RoutedEventArgs e)
    {
        if (_sessionTask is not null)
        {
            return;
        }

        var name = OperatorNameTextBox.Text.Trim();
        var organization = OrganizationTextBox.Text.Trim();
        if (!IsValidLabel(name) || !IsValidLabel(organization))
        {
            StatusText.Text = "Informe seu nome e a organização (até 100 caracteres).";
            return;
        }

        var host = LanAddressTextBox.Text.Trim();
        if (host.Length == 0)
        {
            StatusText.Text = "Informe o IP ou hostname do cliente.";
            return;
        }

        if (!int.TryParse(LanPortTextBox.Text.Trim(), out var port) || port is < 1024 or > 65535)
        {
            StatusText.Text = "Informe uma porta entre 1024 e 65535.";
            return;
        }

        CertificateFingerprint clientPin;
        try
        {
            clientPin = CertificateFingerprint.Parse(NormalizeFingerprint(ClientFingerprintTextBox.Text));
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            StatusText.Text = "Impressão digital do cliente inválida: são 64 caracteres hexadecimais (com ou sem ':').";
            return;
        }

        var scope = AccessScope.ViewScreen;
        if (RequestControlCheckBox.IsChecked == true)
        {
            scope |= AccessScope.ControlInput;
        }

        var claim = new LanIdentityClaim(
            LanPeerRole.Operator,
            $"{Environment.UserName}@{Environment.MachineName}",
            name,
            organization,
            _identity.Fingerprint.ToString());
        _sessionCancellation = new CancellationTokenSource();
        Interlocked.Exchange(ref _testCommands, 0);
        SetBusy(true);
        StatusText.Text = $"Conectando a {host}:{port}…";
        _sessionTask = RunSessionAsync(host, port, clientPin, claim, scope, _sessionCancellation.Token);
    }

    private async Task RunSessionAsync(
        string host,
        int port,
        CertificateFingerprint clientPin,
        LanIdentityClaim claim,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        string outcome;
        LanAuthenticatedConnection? connection = null;
        try
        {
            connection = await new LanTlsConnector().ConnectAsync(host, port, _identity, clientPin, ConnectTimeout, cancellationToken);
            StatusText.Text = "Canal TLS autenticado. Pareando identidades…";
            var verifiedClient = await LanPairingHandshake.PairWithClientAsync(
                connection,
                claim,
                new PinnedPeerApproval(clientPin),
                cancellationToken);
            await using var session = new LanOperatorSession(connection, verifiedClient);
            session.StateChanged += OnSessionStateChanged;
            _session = session;
            _clientName = verifiedClient.DisplayName;
            StatusText.Text = $"Pareado com {verifiedClient.DisplayName}. Enviando pedido de acesso…";
            try
            {
                await session.RunAsync(scope, cancellationToken);
            }
            finally
            {
                session.StateChanged -= OnSessionStateChanged;
                _session = null;
                _viewer?.CloseForEndedSession();
                _viewer = null;
            }

            outcome = LanSessionMessages.DescribeTermination(session.TerminationReason);
        }
        catch (LanConnectionException exception)
        {
            outcome = LanSessionMessages.DescribeConnectionFailure(exception.Failure);
        }
        catch (LanPairingRejectedException)
        {
            outcome = "O cliente não confirmou o pareamento.";
        }
        catch (LanPairingException)
        {
            outcome = "Pareamento inválido: a identidade do cliente não confere com a impressão digital informada.";
        }
        catch (ArgumentException)
        {
            outcome = "IP ou hostname inválido.";
        }
        catch (SocketException)
        {
            outcome = "O nome não foi encontrado na rede local.";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException)
        {
            outcome = "A conexão com o cliente caiu durante o pareamento. Confirme se o cliente cadastrou a sua impressão digital.";
        }
        catch (OperationCanceledException)
        {
            outcome = "Conexão cancelada.";
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
        }

        StatusText.Text = outcome;
        _sessionCancellation?.Dispose();
        _sessionCancellation = null;
        _sessionTask = null;
        SetBusy(false);
    }

    private void OnSessionStateChanged(object? sender, LanOperatorSessionState state) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (sender is not LanOperatorSession session)
            {
                return;
            }

            StatusText.Text = state switch
            {
                LanOperatorSessionState.Requesting => "Pedido enviado. Aguardando o cliente aceitar (expira em 2 minutos).",
                LanOperatorSessionState.Negotiating => $"Cliente aceitou: {LanSessionMessages.DescribeScope(session.GrantedScope)}. Negociando conexão direta…",
                LanOperatorSessionState.Connected =>
                    $"Conectado. Escopo concedido: {LanSessionMessages.DescribeScope(session.GrantedScope)}. A tela do cliente abre em outra janela.",
                LanOperatorSessionState.Rejected => "O cliente recusou o pedido.",
                _ => StatusText.Text
            };
            SendTestCommandButton.IsEnabled =
                state == LanOperatorSessionState.Connected && session.GrantedScope.HasFlag(AccessScope.ControlInput);
            if (state == LanOperatorSessionState.Connected && _viewer is null && ReferenceEquals(session, _session))
            {
                _viewer = new ViewerWindow(session, _clientName) { Owner = this };
                _viewer.Closed += (_, _) => _viewer = null;
                _viewer.Show();
            }
        });

    private async void OnSendTestCommandClick(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session)
        {
            return;
        }

        var sequence = Interlocked.Increment(ref _testCommands);
        try
        {
            await session.SendInputAsync(PeerChannel.Control, Encoding.UTF8.GetBytes($"test:{sequence}"), CancellationToken.None);
            StatusText.Text = $"Comando de teste {sequence} enviado pelo canal de controle.";
        }
        catch (UnauthorizedAccessException)
        {
            StatusText.Text = "O cliente não concedeu controle nesta sessão.";
        }
        catch (Exception exception) when (exception is PeerTransportException or InvalidOperationException or ObjectDisposedException)
        {
            StatusText.Text = "Não foi possível enviar: a conexão direta não está ativa.";
        }
    }

    private async void OnEndSessionClick(object sender, RoutedEventArgs e)
    {
        EndSessionButton.IsEnabled = false;
        if (_session is { } session)
        {
            await session.EndAsync();
        }
        else if (_sessionCancellation is { } cancellation)
        {
            await cancellation.CancelAsync();
        }
    }

    private void OnCopyFingerprintClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(LocalFingerprintTextBox.Text);
            StatusText.Text = "Impressão digital copiada. Envie ao cliente por um canal confiável.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            StatusText.Text = "Não foi possível acessar a área de transferência; selecione o texto e copie manualmente.";
        }
    }

    private void OnWanUnavailableClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "A conexão WAN por ID ainda não foi implementada (depende de domínio, conta Cloudflare e provedor de identidade).";
    }

    private void SetBusy(bool busy)
    {
        ConnectLanButton.IsEnabled = !busy;
        EndSessionButton.IsEnabled = busy;
        SendTestCommandButton.IsEnabled = false;
        OperatorNameTextBox.IsEnabled = !busy;
        OrganizationTextBox.IsEnabled = !busy;
        LanAddressTextBox.IsEnabled = !busy;
        LanPortTextBox.IsEnabled = !busy;
        ClientFingerprintTextBox.IsEnabled = !busy;
        RequestControlCheckBox.IsEnabled = !busy;
    }

    private static bool IsValidLabel(string value) =>
        value.Length is > 0 and <= 100 && !value.Any(char.IsControl);

    private static string NormalizeFingerprint(string value) =>
        new([.. value.Where(character => !char.IsWhiteSpace(character) && character != '-')]);

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_shutdownComplete && _sessionTask is not null)
        {
            // Notify the client before exiting.
            e.Cancel = true;
            IsEnabled = false;
            _ = ShutdownAndCloseAsync();
            return;
        }

        base.OnClosing(e);
    }

    private async Task ShutdownAndCloseAsync()
    {
        try
        {
            if (_session is { } session)
            {
                await session.EndAsync();
            }

            if (_sessionCancellation is { } cancellation)
            {
                await cancellation.CancelAsync();
            }

            if (_sessionTask is { } task)
            {
                await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch (TimeoutException)
        {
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
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sessionCancellation?.Cancel();
        _identity.Dispose();
        GC.SuppressFinalize(this);
    }
}
