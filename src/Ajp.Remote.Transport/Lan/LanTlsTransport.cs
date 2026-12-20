using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Ajp.Remote.Transport.Lan;

public sealed record LanListenerOptions(
    IReadOnlyList<IPAddress> BindAddresses,
    int Port = 47950,
    int Backlog = 16,
    int MaximumConcurrentConnections = 4,
    TimeSpan? HandshakeTimeout = null,
    int MaximumPendingHandshakes = 32,
    int MaximumPendingHandshakesPerAddress = 4)
{
    public TimeSpan EffectiveHandshakeTimeout => HandshakeTimeout ?? TimeSpan.FromSeconds(15);

    public void Validate(ILanAddressAuthorizer addressAuthorizer)
    {
        ArgumentNullException.ThrowIfNull(addressAuthorizer);
        if (BindAddresses is null || BindAddresses.Count == 0)
        {
            throw new InvalidOperationException("Ao menos um endereço de bind explícito é obrigatório.");
        }

        if (BindAddresses.Count > 16 || BindAddresses.Distinct().Count() != BindAddresses.Count)
        {
            throw new InvalidOperationException("A lista de endereços de bind é inválida.");
        }

        foreach (var address in BindAddresses)
        {
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
                address.IsIPv6Multicast || !addressAuthorizer.IsAllowed(address))
            {
                throw new InvalidOperationException("Bind amplo ou fora da política LAN não é permitido.");
            }
        }

        SystemLanEndpointResolver.ValidatePort(Port);
        if (Backlog is < 1 or > 128)
        {
            throw new InvalidOperationException("O backlog LAN deve estar entre 1 e 128.");
        }

        if (MaximumConcurrentConnections is < 1 or > 32)
        {
            throw new InvalidOperationException("O limite de conexões LAN deve estar entre 1 e 32.");
        }

        if (MaximumPendingHandshakes is < 1 or > 128 ||
            MaximumPendingHandshakesPerAddress < 1 || MaximumPendingHandshakesPerAddress > MaximumPendingHandshakes)
        {
            throw new InvalidOperationException("Os limites de handshakes pendentes são inválidos.");
        }

        if (EffectiveHandshakeTimeout < TimeSpan.FromSeconds(1) || EffectiveHandshakeTimeout > TimeSpan.FromMinutes(1))
        {
            throw new InvalidOperationException("O timeout TLS deve estar entre um segundo e um minuto.");
        }
    }
}

public sealed class LanAuthenticatedConnection : IAsyncDisposable
{
    private readonly TcpClient? _client;

    internal LanAuthenticatedConnection(
        TcpClient client,
        SslStream stream,
        CertificateFingerprint peerFingerprint,
        CertificateFingerprint localFingerprint)
    {
        _client = client;
        Stream = stream;
        PeerFingerprint = peerFingerprint;
        LocalFingerprint = localFingerprint;
        RemoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint;
    }

    /// <summary>Same mutual TLS, carried by the internet relay tunnel instead of a direct TCP connection.</summary>
    internal LanAuthenticatedConnection(
        SslStream stream,
        CertificateFingerprint peerFingerprint,
        CertificateFingerprint localFingerprint)
    {
        Stream = stream;
        PeerFingerprint = peerFingerprint;
        LocalFingerprint = localFingerprint;
        IsInternet = true;
    }

    /// <summary>True only for connections opened by ID; the LAN never uses external servers.</summary>
    public bool IsInternet { get; }

    public SslStream Stream { get; }

    public CertificateFingerprint PeerFingerprint { get; }

    public CertificateFingerprint LocalFingerprint { get; }

    public IPEndPoint? RemoteEndPoint { get; }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Stream.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _client?.Dispose();
        }
    }
}

public sealed class LanTlsConnector
{
    private readonly SystemLanEndpointResolver _resolver;

    public LanTlsConnector(SystemLanEndpointResolver? resolver = null)
    {
        _resolver = resolver ?? new SystemLanEndpointResolver();
    }

    public async ValueTask<LanAuthenticatedConnection> ConnectAsync(
        string hostOrAddress,
        int port,
        LanLocalIdentity operatorIdentity,
        CertificateFingerprint expectedClientFingerprint,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operatorIdentity);
        ArgumentNullException.ThrowIfNull(expectedClientFingerprint);
        if (timeout < TimeSpan.FromSeconds(1) || timeout > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        IReadOnlyList<IPEndPoint> endpoints;
        try
        {
            endpoints = await _resolver.ResolveAsync(hostOrAddress, port, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException exception)
        {
            throw new LanConnectionException(LanConnectionFailure.HostNotFound, "Não foi possível resolver o host pelo sistema operacional.", exception);
        }

        LanConnectionException? lastFailure = null;
        foreach (var endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await ConnectEndpointAsync(
                    endpoint,
                    hostOrAddress,
                    operatorIdentity,
                    expectedClientFingerprint,
                    timeout,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (LanConnectionException exception)
            {
                lastFailure = exception;
            }
        }

        throw lastFailure ?? new LanConnectionException(
            LanConnectionFailure.FirewallOrNetworkUnavailable,
            "Nenhum endpoint LAN autorizado pôde ser conectado.");
    }

    private static async ValueTask<LanAuthenticatedConnection> ConnectEndpointAsync(
        IPEndPoint endpoint,
        string targetHost,
        LanLocalIdentity operatorIdentity,
        CertificateFingerprint expectedClientFingerprint,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var client = new TcpClient(endpoint.AddressFamily);
        try
        {
            await client.ConnectAsync(endpoint.Address, endpoint.Port, timeoutSource.Token).ConfigureAwait(false);
            CertificateFingerprint? observedFingerprint = null;
            var stream = new SslStream(
                client.GetStream(),
                leaveInnerStreamOpen: false,
                (_, certificate, _, _) =>
                {
                    if (certificate is null)
                    {
                        return false;
                    }

                    observedFingerprint = CertificateFingerprint.FromCertificate(certificate);
                    return observedFingerprint.Equals(expectedClientFingerprint);
                });

            try
            {
                var options = new SslClientAuthenticationOptions
                {
                    TargetHost = targetHost,
                    ClientCertificates = new X509CertificateCollection { operatorIdentity.Certificate },
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    EncryptionPolicy = EncryptionPolicy.RequireEncryption,
                    AllowRenegotiation = false
                };
                await stream.AuthenticateAsClientAsync(options, timeoutSource.Token).ConfigureAwait(false);
                if (observedFingerprint is null)
                {
                    throw new AuthenticationException("O peer não apresentou identidade criptográfica.");
                }

                return new LanAuthenticatedConnection(client, stream, observedFingerprint, operatorIdentity.Fingerprint);
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            client.Dispose();
            throw new LanConnectionException(LanConnectionFailure.TimedOut, "A conexão LAN expirou.", exception);
        }
        catch (AuthenticationException exception)
        {
            client.Dispose();
            throw new LanConnectionException(LanConnectionFailure.TlsAuthenticationFailed, "A identidade TLS ou fingerprint foi rejeitada.", exception);
        }
        catch (SocketException exception)
        {
            client.Dispose();
            throw MapSocketFailure(exception);
        }
        catch (IOException exception) when (exception.InnerException is SocketException socketException)
        {
            client.Dispose();
            throw MapSocketFailure(socketException);
        }
        catch (IOException exception)
        {
            // The peer aborted the TLS handshake, typically because it rejected our certificate pin.
            client.Dispose();
            throw new LanConnectionException(LanConnectionFailure.TlsAuthenticationFailed, "O peer encerrou o handshake TLS; identidade não autorizada ou pareamento ausente.", exception);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static LanConnectionException MapSocketFailure(SocketException exception)
    {
        var failure = exception.SocketErrorCode == SocketError.ConnectionRefused
            ? LanConnectionFailure.ConnectionRefused
            : LanConnectionFailure.FirewallOrNetworkUnavailable;
        return new LanConnectionException(failure, "A conexão foi recusada ou bloqueada pela rede/firewall.", exception);
    }
}

/// <summary>
/// Accepts on every bind address independently. Unauthenticated handshakes have their own global and
/// per-source limits, so idle peers cannot consume the slots reserved for authenticated connections.
/// Connections above any limit are closed immediately instead of waiting.
/// </summary>
public sealed class LanTlsListener
{
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(100);
    private readonly LanListenerOptions _options;
    private readonly LanLocalIdentity _clientIdentity;
    private readonly ICertificatePinAuthorizer _operatorPins;
    private readonly ILanAddressAuthorizer _addressAuthorizer;
    private long _connectionSequence;

    public LanTlsListener(
        LanListenerOptions options,
        LanLocalIdentity clientIdentity,
        ICertificatePinAuthorizer operatorPins,
        ILanAddressAuthorizer? addressAuthorizer = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clientIdentity = clientIdentity ?? throw new ArgumentNullException(nameof(clientIdentity));
        _operatorPins = operatorPins ?? throw new ArgumentNullException(nameof(operatorPins));
        _addressAuthorizer = addressAuthorizer ?? new PrivateLanAddressAuthorizer();
        _options.Validate(_addressAuthorizer);
    }

    public async Task RunAsync(
        Func<LanAuthenticatedConnection, CancellationToken, ValueTask> connectionHandler,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connectionHandler);
        var listeners = _options.BindAddresses.Select(address => new TcpListener(address, _options.Port)).ToArray();
        var active = new ConcurrentDictionary<long, Task>();
        using var sessionSlots = new SemaphoreSlim(_options.MaximumConcurrentConnections);
        var pending = new PendingHandshakes(_options.MaximumPendingHandshakes, _options.MaximumPendingHandshakesPerAddress);
        using var registration = cancellationToken.Register(() =>
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }
        });

        try
        {
            foreach (var listener in listeners)
            {
                listener.Start(_options.Backlog);
            }

            var loops = listeners.Select(listener => AcceptLoopAsync(
                listener,
                sessionSlots,
                pending,
                active,
                connectionHandler,
                cancellationToken));
            await Task.WhenAll(loops).ConfigureAwait(false);
        }
        catch (SocketException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }

            await Task.WhenAll(active.Values.ToArray()).ConfigureAwait(false);
        }
    }

    private async Task AcceptLoopAsync(
        TcpListener listener,
        SemaphoreSlim sessionSlots,
        PendingHandshakes pending,
        ConcurrentDictionary<long, Task> active,
        Func<LanAuthenticatedConnection, CancellationToken, ValueTask> connectionHandler,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException exception) when (
                !cancellationToken.IsCancellationRequested &&
                exception.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
                // The remote peer gave up before the accept completed; keep serving this address.
                await Task.Delay(AcceptRetryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!TryGetRemoteAddress(client, out var remoteAddress) || !pending.TryEnter(remoteAddress))
            {
                client.Dispose();
                continue;
            }

            var id = Interlocked.Increment(ref _connectionSequence);
            var task = HandleClientAsync(client, remoteAddress, sessionSlots, pending, connectionHandler, cancellationToken);
            active.TryAdd(id, task);
            _ = task.ContinueWith(
                (completedTask, state) =>
                {
                    var tasks = (ConcurrentDictionary<long, Task>)state!;
                    tasks.TryRemove(id, out var _);
                    _ = completedTask.Exception;
                },
                active,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleClientAsync(
        TcpClient client,
        IPAddress remoteAddress,
        SemaphoreSlim sessionSlots,
        PendingHandshakes pending,
        Func<LanAuthenticatedConnection, CancellationToken, ValueTask> connectionHandler,
        CancellationToken listenerCancellation)
    {
        var isPending = true;
        var hasSessionSlot = false;
        try
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(listenerCancellation);
            timeoutSource.CancelAfter(_options.EffectiveHandshakeTimeout);
            CertificateFingerprint? peerFingerprint = null;
            var stream = new SslStream(
                client.GetStream(),
                leaveInnerStreamOpen: false,
                (_, certificate, _, _) =>
                {
                    if (certificate is null)
                    {
                        return false;
                    }

                    peerFingerprint = CertificateFingerprint.FromCertificate(certificate);
                    return _operatorPins.TryAuthorize(LanPeerRole.Operator, peerFingerprint);
                });

            try
            {
                var options = new SslServerAuthenticationOptions
                {
                    ServerCertificate = _clientIdentity.Certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    EncryptionPolicy = EncryptionPolicy.RequireEncryption,
                    AllowRenegotiation = false
                };
                await stream.AuthenticateAsServerAsync(options, timeoutSource.Token).ConfigureAwait(false);
                if (peerFingerprint is null)
                {
                    return;
                }

                pending.Exit(remoteAddress);
                isPending = false;
                hasSessionSlot = sessionSlots.Wait(0, CancellationToken.None);
                if (!hasSessionSlot)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    return;
                }

                await using var connection = new LanAuthenticatedConnection(
                    client,
                    stream,
                    peerFingerprint,
                    _clientIdentity.Fingerprint);
                await connectionHandler(connection, listenerCancellation).ConfigureAwait(false);
                client = null!;
            }
            catch (Exception exception) when (
                exception is AuthenticationException or IOException or OperationCanceledException)
            {
                // Rejected pin, aborted handshake, timeout or listener shutdown: drop this peer only.
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            client?.Dispose();
            if (isPending)
            {
                pending.Exit(remoteAddress);
            }

            if (hasSessionSlot)
            {
                sessionSlots.Release();
            }
        }
    }

    private static bool TryGetRemoteAddress(TcpClient client, out IPAddress address)
    {
        try
        {
            address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            address = IPAddress.None;
        }

        return !address.Equals(IPAddress.None);
    }

    private sealed class PendingHandshakes(int maximum, int maximumPerAddress)
    {
        private readonly object _sync = new();
        private readonly Dictionary<IPAddress, int> _byAddress = [];
        private int _total;

        public bool TryEnter(IPAddress address)
        {
            lock (_sync)
            {
                var current = _byAddress.GetValueOrDefault(address);
                if (_total >= maximum || current >= maximumPerAddress)
                {
                    return false;
                }

                _byAddress[address] = current + 1;
                _total++;
                return true;
            }
        }

        public void Exit(IPAddress address)
        {
            lock (_sync)
            {
                _total--;
                if (--_byAddress[address] == 0)
                {
                    _byAddress.Remove(address);
                }
            }
        }
    }
}
