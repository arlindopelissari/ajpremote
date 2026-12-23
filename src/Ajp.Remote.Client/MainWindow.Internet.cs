using System.IO;
using System.Reflection;
using Ajp.Remote.Core.Lan;
using Ajp.Remote.Transport.Lan;
using Ajp.Remote.Transport.Wan;

namespace Ajp.Remote.Client;

/// <summary>Keeps this PC reachable by ID through one outbound connection. No port is opened and no firewall rule is needed.</summary>
public partial class MainWindow
{
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>Set at build time (AjpRemoteServer). Without it the app only works on the local network.</summary>
    private static readonly Uri? Server = Assembly.GetExecutingAssembly()
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "AjpRemoteServer")?.Value is { Length: > 0 } value
            ? new Uri(value, UriKind.Absolute)
            : null;

    private WanRelayClient? _relay;
    private CancellationTokenSource? _internetCancellation;
    private Task? _internetTask;
    private string? _remoteId;

    internal void StartInternet()
    {
        if (_internetTask is not null || Server is null || !_profile.UseInternet)
        {
            RenderRemoteId(Server is null ? null : "Desligado nas configurações.");
            return;
        }

        _relay ??= new WanRelayClient(Server, _identity);
        _internetCancellation = new CancellationTokenSource();
        _internetTask = RunInternetAsync(_relay, _internetCancellation.Token);
    }

    private async Task StopInternetAsync()
    {
        if (_internetTask is not { } task || _internetCancellation is not { } cancellation)
        {
            return;
        }

        LanClientSession? session;
        lock (_sync)
        {
            session = _incomingIsInternet ? _incomingSession : null;
        }

        if (session is not null)
        {
            await session.EndByUserAsync();
        }

        await cancellation.CancelAsync();
        try
        {
            await task.WaitAsync(ShutdownTimeout);
        }
        catch (TimeoutException)
        {
        }

        cancellation.Dispose();
        _internetCancellation = null;
        _internetTask = null;
        _remoteId = null;
    }

    private async Task RunInternetAsync(WanRelayClient relay, CancellationToken cancellationToken)
    {
        var delay = FirstRetryDelay;
        var calls = new List<Task>();
        while (!cancellationToken.IsCancellationRequested)
        {
            RenderRemoteId("Conectando à internet…");
            string problem;
            try
            {
                var id = await relay.RegisterAsync(isTemporary: !_remember, cancellationToken);
                await relay.RunOnlineAsync(
                    id,
                    () => Dispatcher.Invoke(() =>
                    {
                        _remoteId = id;
                        delay = FirstRetryDelay;
                        RenderRemoteId(_remember
                            ? "Pronto para conectar pela internet."
                            : "Este ID é temporário: não foi possível gravar neste PC.");
                        OnInternetOnlineForLicense();
                    }),
                    call =>
                    {
                        lock (_sync)
                        {
                            if (_incomingBusy)
                            {
                                return false;
                            }
                        }

                        lock (calls)
                        {
                            calls.RemoveAll(item => item.IsCompleted);
                            calls.Add(AnswerCallAsync(relay, id, call, cancellationToken));
                        }

                        return true;
                    },
                    cancellationToken);
                problem = string.Empty;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (WanRelayException exception) when (exception.Failure == WanFailure.Replaced)
            {
                _remoteId = null;
                RenderRemoteId("Este ID está aberto em outra janela do DeskLume.");
                break;
            }
            catch (WanRelayException exception)
            {
                problem = DescribeInternetFailure(exception.Failure);
            }

            _remoteId = null;
            RenderRemoteId($"{problem} Tentando de novo…");
            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            delay = delay * 2 < MaximumRetryDelay ? delay * 2 : MaximumRetryDelay;
        }

        Task[] pending;
        lock (calls)
        {
            pending = [.. calls];
        }

        await Task.WhenAll(pending);
    }

    private async Task AnswerCallAsync(WanRelayClient relay, string ownId, WanIncomingCall call, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await relay.AnswerAsync(ownId, call, cancellationToken);
            // Until the request is accepted, the caller learns nothing about this PC beyond the ID it already has.
            var claim = new LanIdentityClaim(LanPeerRole.Client, ownId, RemoteId.Format(ownId), "Internet", _identity.Fingerprint.ToString());
            await HandleIncomingAsync(connection, claim, new PinnedPeerApproval(call.CallerFingerprint), call.CallerId, cancellationToken);
        }
        catch (Exception exception) when (exception is WanRelayException or OperationCanceledException or IOException)
        {
            // The caller gave up or failed verification before anything was shown here.
        }
    }

    private async Task<LanAuthenticatedConnection> CallByIdAsync(LanContact contact, CancellationToken cancellationToken)
    {
        if (_relay is not { } relay || _remoteId is not { } ownId)
        {
            throw new WanRelayException(WanFailure.ServerUnreachable, "Este PC ainda não está conectado à internet.");
        }

        var known = contact.Fingerprint.Length == 0 ? null : contact.ParseFingerprint();
        return await relay.CallAsync(ownId, contact.Host, known, cancellationToken);
    }

    private void RenderRemoteId(string? status)
    {
        var lan = LanLocalAddresses.GetPreferredAddress()?.ToString();
        if (Server is null)
        {
            AddressLabel.Text = "Seu endereço";
            LocalAddressTextBox.Text = lan ?? "Sem rede local";
            ComputerNameText.Text = Environment.MachineName;
            return;
        }

        AddressLabel.Text = "Seu ID";
        LocalAddressTextBox.Text = _remoteId is { } id ? RemoteId.Format(id) : "—";
        ComputerNameText.Text = status;
        LanAddressText.Text = $"Na rede local: {lan ?? "sem rede"} ({Environment.MachineName})";
    }

    private static string DescribeInternetFailure(WanFailure failure) => failure switch
    {
        WanFailure.TargetUnavailable =>
            "Esse ID não está disponível. Confira o número e se o DeskLume está aberto e conectado no outro PC.",
        WanFailure.RateLimited => "Muitas tentativas seguidas. Aguarde um minuto.",
        WanFailure.IdentityRejected => "A identidade não foi confirmada.",
        _ => "Sem conexão com o servidor do DeskLume."
    };
}
