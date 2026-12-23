using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Ajp.Remote.Transport.Lan;

namespace Ajp.Remote.Transport.Wan;

public enum AccountFailure
{
    ServerUnreachable,
    WrongCredentials,
    EmailNotVerified,
    /// <summary>The sign-in of this PC ended (left the account, or released by another PC).</summary>
    SignedOut,
    /// <summary>The Windows clock is more than an hour off.</summary>
    ClockSkew,
    /// <summary>The server does not know this PC's key: it must be online by ID first.</summary>
    DeviceNotVerified,
    RateLimited,
    TooManyReleases,
    Unavailable,
}

public sealed class AccountServiceException(AccountFailure failure, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public AccountFailure Failure { get; } = failure;
}

/// <summary>License exactly as the server signed it; checked by the caller with the built-in public key.</summary>
public sealed record LicenseEnvelope(string Payload, string Signature);

/// <summary>A PC that holds a seat of the account.</summary>
public sealed record AccountSeat(string DeviceId, long BoundAt, long LastSeenAt);

public sealed record LicenseAnswer(string? Token, string? Email, LicenseEnvelope License, IReadOnlyList<AccountSeat> Devices);

public sealed record FreePolicyAnswer(int Version, int IntervalSeconds, IReadOnlyList<int> PauseSeconds, int ResetAfterIdleHours);

public sealed record CampaignAnswer(string Id, string Title, string Body, string? ButtonText, string? TargetUrl);

/// <summary>
/// The app's side of the DeskLume account API. Every request carries a proof signed with this PC's key, so a copied
/// token or license is useless on another PC. Passwords go only to the server, over HTTPS, and are never stored.
/// </summary>
public sealed class AccountServiceClient : IDisposable
{
    private const int MaximumAnswerBytes = 64 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false };
    private readonly Uri _server;
    private readonly LanLocalIdentity _identity;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;

    public AccountServiceClient(Uri server, LanLocalIdentity identity)
        : this(server, identity, new SocketsHttpHandler { AllowAutoRedirect = false }, TimeProvider.System)
    {
    }

    internal AccountServiceClient(Uri server, LanLocalIdentity identity, HttpMessageHandler handler, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(handler);
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        if (!server.IsAbsoluteUri || server.UserInfo.Length != 0 ||
            !(server.Scheme == Uri.UriSchemeHttps || (server.Scheme == Uri.UriSchemeHttp && server.IsLoopback)))
        {
            throw new ArgumentException("O servidor deve usar HTTPS; HTTP só é aceito neste próprio PC, para desenvolvimento.", nameof(server));
        }

        _server = server;
        _http = new HttpClient(handler) { Timeout = RequestTimeout, MaxResponseContentBufferSize = MaximumAnswerBytes };
    }

    /// <summary>Signs this PC in. The e-mail is sent as typed; the server compares it without case.</summary>
    public async Task<LicenseAnswer> ActivateAsync(string deviceId, string email, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(password);
        var normalized = email.Trim().ToLowerInvariant();
        var body = Proof("activate", deviceId, normalized);
        body["email"] = normalized;
        body["password"] = password;
        var answer = await SendAsync<LicenseAnswer>("/v1/licenses/activate", body, token: null, cancellationToken).ConfigureAwait(false);
        return Check(answer, requireToken: true);
    }

    public async Task<LicenseAnswer> VerifyAsync(string deviceId, string token, CancellationToken cancellationToken) =>
        Check(await SendAsync<LicenseAnswer>("/v1/licenses/verify", Proof("verify", deviceId, string.Empty), token, cancellationToken).ConfigureAwait(false), requireToken: false);

    /// <summary>
    /// Frees the seat of <paramref name="releaseDeviceId"/>. Returns null when it is this PC: it then left the account.
    /// Otherwise returns this PC's new license.
    /// </summary>
    public async Task<LicenseAnswer?> ReleaseAsync(string deviceId, string token, string releaseDeviceId, CancellationToken cancellationToken)
    {
        if (!RemoteId.IsValid(releaseDeviceId))
        {
            throw new ArgumentException("ID inválido.", nameof(releaseDeviceId));
        }

        var body = Proof("release", deviceId, releaseDeviceId);
        body["releaseDeviceId"] = releaseDeviceId;
        var answer = await SendAsync<JsonElement>("/v1/licenses/release", body, token, cancellationToken).ConfigureAwait(false);
        if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
            status.GetString() == "signed_out")
        {
            return null;
        }

        try
        {
            return Check(answer.Deserialize<LicenseAnswer>(Json), requireToken: false);
        }
        catch (JsonException exception)
        {
            throw Unreachable(exception);
        }
    }

    /// <summary>Starts a Free pause; returns its number and length in seconds, as counted by the server.</summary>
    public async Task<(int PauseNumber, int PauseSeconds)> ReportPauseAsync(string deviceId, CancellationToken cancellationToken)
    {
        var answer = await SendAsync<PauseAnswer>("/v1/free-usage", Proof("free-pause", deviceId, string.Empty), token: null, cancellationToken).ConfigureAwait(false);
        return answer is { PauseNumber: >= 1, PauseSeconds: >= 1 and <= 3_600 }
            ? (answer.PauseNumber, answer.PauseSeconds)
            : throw new AccountServiceException(AccountFailure.ServerUnreachable, "O servidor devolveu uma resposta inválida.");
    }

    public async Task<FreePolicyAnswer> GetFreePolicyAsync(CancellationToken cancellationToken) =>
        await SendAsync<FreePolicyAnswer>("/v1/free-policy", body: null, token: null, cancellationToken).ConfigureAwait(false)
            ?? throw new AccountServiceException(AccountFailure.ServerUnreachable, "O servidor devolveu uma resposta inválida.");

    public async Task<IReadOnlyList<CampaignAnswer>> GetCampaignsAsync(CancellationToken cancellationToken) =>
        (await SendAsync<CampaignsAnswer>("/v1/campaigns", body: null, token: null, cancellationToken).ConfigureAwait(false))?.Campaigns ?? [];

    public void Dispose() => _http.Dispose();

    /// <summary>Text signed by this PC; the server checks it with the key registered for the ID.</summary>
    public static string ProofText(string action, string deviceId, long timestamp, string extra) =>
        $"desklume-app-v1\n{action}\n{deviceId}\n{timestamp.ToString(CultureInfo.InvariantCulture)}\n{extra}";

    private Dictionary<string, object> Proof(string action, string deviceId, string extra)
    {
        if (!RemoteId.IsValid(deviceId))
        {
            throw new ArgumentException("ID inválido.", nameof(deviceId));
        }

        var timestamp = _time.GetUtcNow().ToUnixTimeSeconds();
        byte[] signature;
        try
        {
            using var key = _identity.Certificate.GetECDsaPrivateKey()
                ?? throw new CryptographicException("A identidade local não possui chave P-256.");
            signature = key.SignData(Encoding.UTF8.GetBytes(ProofText(action, deviceId, timestamp, extra)), HashAlgorithmName.SHA256);
        }
        catch (Exception exception) when (exception is CryptographicException or ObjectDisposedException or InvalidOperationException)
        {
            throw new AccountServiceException(AccountFailure.Unavailable, "A identidade deste PC não conseguiu assinar o pedido. Feche e abra o DeskLume.", exception);
        }

        return new Dictionary<string, object>
        {
            ["deviceId"] = deviceId,
            ["timestamp"] = timestamp,
            ["signature"] = Convert.ToBase64String(signature),
        };
    }

    private async Task<T?> SendAsync<T>(string path, Dictionary<string, object>? body, string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri(_server, path));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.OK)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken).ConfigureAwait(false);
            }

            var code = await ReadCodeAsync(response, cancellationToken).ConfigureAwait(false);
            throw Describe(response.StatusCode, code);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Unreachable(exception);
        }
    }

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var error = await response.Content.ReadFromJsonAsync<ErrorAnswer>(Json, cancellationToken).ConfigureAwait(false);
            return error?.Code;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or HttpRequestException)
        {
            return null;
        }
    }

    private static AccountServiceException Describe(HttpStatusCode status, string? code) => code switch
    {
        "invalid_credentials" => new(AccountFailure.WrongCredentials, "E-mail ou senha incorretos."),
        "email_not_verified" => new(AccountFailure.EmailNotVerified, "Confirme o e-mail antes de entrar. Procure a mensagem do DeskLume na sua caixa de entrada."),
        "signed_out" => new(AccountFailure.SignedOut, "Este PC saiu da conta. Entre de novo."),
        "clock_skew" => new(AccountFailure.ClockSkew, "O relógio deste PC está errado. Acerte a data e a hora do Windows."),
        "device_not_verified" or "invalid_device" => new(AccountFailure.DeviceNotVerified, "Este PC ainda não foi reconhecido pelo servidor. Espere o ID aparecer e tente de novo."),
        "temporary_device" => new(AccountFailure.DeviceNotVerified, "Este PC está com um ID temporário, que muda a cada abertura. Feche e abra o DeskLume de novo."),
        "too_many_releases" => new(AccountFailure.TooManyReleases, "Limite de trocas de PC do mês atingido. Fale com o suporte."),
        "rate_limited" => new(AccountFailure.RateLimited, "Muitas tentativas. Espere um minuto."),
        "licenses_unavailable" => new(AccountFailure.Unavailable, "As licenças estão indisponíveis no momento. Tente mais tarde."),
        _ when status == HttpStatusCode.TooManyRequests => new(AccountFailure.RateLimited, "Muitas tentativas. Espere um minuto."),
        _ => new(AccountFailure.ServerUnreachable, "O servidor do DeskLume não respondeu como esperado."),
    };

    private static AccountServiceException Unreachable(Exception exception) =>
        new(AccountFailure.ServerUnreachable, "Sem conexão com o servidor do DeskLume.", exception);

    private static LicenseAnswer Check(LicenseAnswer? answer, bool requireToken)
    {
        if (answer is not { License: { Payload: { Length: > 0 }, Signature: { Length: > 0 } } } ||
            (requireToken && answer.Token is not { Length: 64 }) || answer.Token is { } token && !token.All(char.IsAsciiHexDigitLower))
        {
            throw new AccountServiceException(AccountFailure.ServerUnreachable, "O servidor devolveu uma resposta inválida.");
        }

        return answer with { Devices = [.. (answer.Devices ?? []).Where(device => RemoteId.IsValid(device?.DeviceId)).Take(50)] };
    }

    private sealed record PauseAnswer(int PauseNumber, int PauseSeconds);

    private sealed record CampaignsAnswer(IReadOnlyList<CampaignAnswer>? Campaigns);

    private sealed record ErrorAnswer(string? Code);
}
