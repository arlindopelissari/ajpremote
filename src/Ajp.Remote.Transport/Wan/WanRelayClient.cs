using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Transport.Wan;

public enum WanFailure
{
    ServerUnreachable,
    TargetUnavailable,
    RateLimited,
    IdentityRejected,
    /// <summary>The same identity went online elsewhere; reconnecting would make both sides fight.</summary>
    Replaced
}

public sealed class WanRelayException(WanFailure failure, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public WanFailure Failure { get; } = failure;
}

/// <summary>Request announced by the relay. The caller proved to the relay that it owns this key.</summary>
public sealed record WanIncomingCall(string Token, string CallerId, CertificateFingerprint CallerFingerprint);

/// <summary>
/// Reaches other PCs by ID using outbound connections only. The relay is an untrusted tunnel: both apps run mutual TLS
/// inside it, and each side requires the peer key announced for that ID. The relay is trusted only for the first
/// association between an ID and a key; callers pass the key they already know on later connections.
/// </summary>
public sealed class WanRelayClient : IDisposable
{
    private const int MaximumControlMessageBytes = 4 * 1024;
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false };
    private readonly Uri _server;
    private readonly LanLocalIdentity _identity;
    private readonly HttpClient _http;

    public WanRelayClient(Uri server, LanLocalIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(server);
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        if (!server.IsAbsoluteUri || server.UserInfo.Length != 0 ||
            !(server.Scheme == Uri.UriSchemeHttps || (server.Scheme == Uri.UriSchemeHttp && server.IsLoopback)))
        {
            throw new ArgumentException("O servidor deve usar HTTPS; HTTP só é aceito neste próprio PC, para desenvolvimento.", nameof(server));
        }

        _server = server;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = StepTimeout };
    }

    /// <summary>Gets the ID of this identity: always the same for the same key.</summary>
    public async Task<string> RegisterAsync(bool isTemporary, CancellationToken cancellationToken)
    {
        using var key = GetPrivateKey();
        var request = new RegistrationRequest(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), isTemporary);
        try
        {
            using var response = await _http.PostAsJsonAsync(new Uri(_server, "/v1/devices"), request, Json, cancellationToken).ConfigureAwait(false);
            ThrowForStatus(response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<RegistrationResponse>(Json, cancellationToken).ConfigureAwait(false);
            return RemoteId.IsValid(body?.DeviceId)
                ? body!.DeviceId
                : throw new WanRelayException(WanFailure.ServerUnreachable, "O servidor devolveu um ID inválido.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new WanRelayException(WanFailure.ServerUnreachable, "O servidor não respondeu.", exception);
        }
    }

    /// <summary>
    /// Stays reachable until cancelled or disconnected. <paramref name="onCall"/> returns false to refuse right away;
    /// true means the caller will be handled with <see cref="AnswerAsync"/>.
    /// </summary>
    public async Task RunOnlineAsync(string ownId, Action onOnline, Func<WanIncomingCall, bool> onCall, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onOnline);
        ArgumentNullException.ThrowIfNull(onCall);
        using var socket = await OpenAuthenticatedAsync($"/v1/device?id={ownId}", "device", ownId, ownId, cancellationToken).ConfigureAwait(false);
        if ((await ReceiveAsync(socket, StepTimeout, cancellationToken).ConfigureAwait(false)).Type != "online")
        {
            throw new WanRelayException(WanFailure.IdentityRejected, "O servidor não confirmou a conexão.");
        }

        onOnline();
        while (true)
        {
            var message = await ReceiveAsync(socket, Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            if (message is not { Type: "call", Call: { Length: 64 } token } || !token.All(char.IsAsciiHexDigitLower) ||
                !RemoteId.IsValid(message.From) || TryParseFingerprint(message.Fingerprint) is not { } fingerprint)
            {
                continue;
            }

            if (!onCall(new WanIncomingCall(token, message.From!, fingerprint)))
            {
                await SendAsync(socket, new ControlMessage("refuse") { Call = token }, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Opens the tunnel for an announced call. This grants nothing: consent is asked later, in the session.</summary>
    public async Task<LanAuthenticatedConnection> AnswerAsync(string ownId, WanIncomingCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        var socket = await OpenAsync($"/v1/answer?id={ownId}&call={call.Token}", cancellationToken).ConfigureAwait(false);
        return await SecureAsync(socket, call.CallerFingerprint, isServer: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Calls a PC by ID. When <paramref name="knownFingerprint"/> is given, any other key is refused, even if the relay
    /// claims that it changed.
    /// </summary>
    public async Task<LanAuthenticatedConnection> CallAsync(
        string ownId,
        string targetId,
        CertificateFingerprint? knownFingerprint,
        CancellationToken cancellationToken)
    {
        if (!RemoteId.IsValid(targetId))
        {
            throw new ArgumentException("ID inválido.", nameof(targetId));
        }

        var socket = await OpenAuthenticatedAsync($"/v1/call?from={ownId}&to={targetId}", "caller", ownId, targetId, cancellationToken).ConfigureAwait(false);
        CertificateFingerprint expected;
        try
        {
            var message = await ReceiveAsync(socket, AnswerTimeout, cancellationToken).ConfigureAwait(false);
            if (message.Type != "ready" || TryParseFingerprint(message.Fingerprint) is not { } announced)
            {
                throw new WanRelayException(WanFailure.TargetUnavailable, "O ID não está disponível.");
            }

            if (knownFingerprint is not null && !knownFingerprint.Equals(announced))
            {
                throw new WanRelayException(WanFailure.IdentityRejected, "A identidade desse ID mudou.");
            }

            expected = announced;
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return await SecureAsync(socket, expected, isServer: false, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _http.Dispose();

    private async Task<LanAuthenticatedConnection> SecureAsync(
        ClientWebSocket socket,
        CertificateFingerprint expected,
        bool isServer,
        CancellationToken cancellationToken)
    {
        CertificateFingerprint? observed = null;
        var stream = new SslStream(new WebSocketStream(socket), leaveInnerStreamOpen: false, (_, certificate, _, _) =>
        {
            observed = certificate is null ? null : CertificateFingerprint.FromCertificate(certificate);
            return expected.Equals(observed);
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(StepTimeout);
        try
        {
            if (isServer)
            {
                await stream.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _identity.Certificate,
                        ClientCertificateRequired = true,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        EncryptionPolicy = EncryptionPolicy.RequireEncryption,
                        AllowRenegotiation = false
                    },
                    timeout.Token).ConfigureAwait(false);
            }
            else
            {
                await stream.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = "ajp-remote",
                        ClientCertificates = new X509CertificateCollection { _identity.Certificate },
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        EncryptionPolicy = EncryptionPolicy.RequireEncryption,
                        AllowRenegotiation = false
                    },
                    timeout.Token).ConfigureAwait(false);
            }

            if (observed is null)
            {
                throw new AuthenticationException("O outro PC não apresentou identidade criptográfica.");
            }

            return new LanAuthenticatedConnection(stream, observed, _identity.Fingerprint);
        }
        catch (Exception exception)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw exception switch
            {
                AuthenticationException or IOException =>
                    new WanRelayException(WanFailure.IdentityRejected, "A identidade do outro PC não foi confirmada.", exception),
                OperationCanceledException when !cancellationToken.IsCancellationRequested =>
                    new WanRelayException(WanFailure.TargetUnavailable, "O outro PC não respondeu.", exception),
                _ => exception
            };
        }
    }

    private async Task<ClientWebSocket> OpenAuthenticatedAsync(
        string path,
        string role,
        string ownId,
        string targetId,
        CancellationToken cancellationToken)
    {
        var socket = await OpenAsync(path, cancellationToken).ConfigureAwait(false);
        try
        {
            var challenge = await ReceiveAsync(socket, StepTimeout, cancellationToken).ConfigureAwait(false);
            if (challenge is not { Type: "challenge", Nonce.Length: 64 })
            {
                throw new WanRelayException(WanFailure.ServerUnreachable, "O servidor não seguiu o protocolo.");
            }

            // The fixed prefix keeps this signature from being valid for anything else.
            var text = $"ajp-remote-v1\n{role}\n{ownId}\n{targetId}\n{challenge.Nonce}";
            using var key = GetPrivateKey();
            var signature = key.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256);
            await SendAsync(socket, new ControlMessage(null) { Signature = Convert.ToBase64String(signature) }, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task<ClientWebSocket> OpenAsync(string path, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = KeepAlive;
        socket.Options.KeepAliveTimeout = KeepAlive;
        socket.Options.CollectHttpResponseDetails = true;
        var address = new UriBuilder(new Uri(_server, path)) { Scheme = _server.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" }.Uri;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(StepTimeout);
        try
        {
            await socket.ConnectAsync(address, timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch (Exception exception)
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            if (status != 0)
            {
                ThrowForStatus(status);
            }

            throw new WanRelayException(WanFailure.ServerUnreachable, "O servidor não respondeu.", exception);
        }
    }

    private static void ThrowForStatus(HttpStatusCode status)
    {
        switch (status)
        {
            case HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.SwitchingProtocols:
                return;
            case HttpStatusCode.TooManyRequests:
                throw new WanRelayException(WanFailure.RateLimited, "Muitas tentativas.");
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                throw new WanRelayException(WanFailure.IdentityRejected, "O servidor não aceitou a identidade deste PC.");
            case HttpStatusCode.NotFound:
                throw new WanRelayException(WanFailure.TargetUnavailable, "A chamada não existe mais.");
            default:
                throw new WanRelayException(WanFailure.ServerUnreachable, "O servidor recusou a conexão.");
        }
    }

    private static async Task<ControlMessage> ReceiveAsync(ClientWebSocket socket, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (limit != Timeout.InfiniteTimeSpan)
        {
            timeout.CancelAfter(limit);
        }

        var buffer = new byte[MaximumControlMessageBytes];
        var length = 0;
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    throw new WanRelayException(
                        (int?)socket.CloseStatus switch
                        {
                            4401 => WanFailure.IdentityRejected,
                            4404 => WanFailure.TargetUnavailable,
                            4409 => WanFailure.Replaced,
                            _ => WanFailure.ServerUnreachable
                        },
                        "O servidor encerrou a conexão.");
                }

                length += result.Count;
                if (result.MessageType != WebSocketMessageType.Text || (length == buffer.Length && !result.EndOfMessage))
                {
                    throw new WanRelayException(WanFailure.ServerUnreachable, "O servidor não seguiu o protocolo.");
                }

                if (result.EndOfMessage)
                {
                    return JsonSerializer.Deserialize<ControlMessage>(buffer.AsSpan(0, length), Json)
                        ?? throw new WanRelayException(WanFailure.ServerUnreachable, "O servidor não seguiu o protocolo.");
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or JsonException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new WanRelayException(WanFailure.ServerUnreachable, "A conexão com o servidor foi perdida.", exception);
        }
    }

    private static async Task SendAsync(ClientWebSocket socket, ControlMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, Json), WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or InvalidOperationException)
        {
            throw new WanRelayException(WanFailure.ServerUnreachable, "A conexão com o servidor foi perdida.", exception);
        }
    }

    private ECDsa GetPrivateKey() => _identity.Certificate.GetECDsaPrivateKey()
        ?? throw new InvalidOperationException("A identidade local não possui chave P-256.");

    private static CertificateFingerprint? TryParseFingerprint(string? value)
    {
        try
        {
            return value is null ? null : CertificateFingerprint.Parse(value);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return null;
        }
    }

    private sealed record RegistrationRequest(string PublicKey, bool Temporary);

    private sealed record RegistrationResponse(string DeviceId);

    private sealed record ControlMessage([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Type)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Nonce { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Signature { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Call { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? From { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Fingerprint { get; init; }
    }
}
