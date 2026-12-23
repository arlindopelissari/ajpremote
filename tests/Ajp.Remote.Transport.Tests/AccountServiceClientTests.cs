using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Ajp.Remote.Transport.Lan;
using Ajp.Remote.Transport.Wan;

namespace Ajp.Remote.Transport.Tests;

[TestClass]
public sealed class AccountServiceClientTests
{
    private const string DeviceId = "123456789012";
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly Uri Server = new("https://remote.example.com");
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_766_318_400);
    private const string LicenseJson = """{"license":{"payload":"cGF5bG9hZA","signature":"c2ln"},"devices":[{"deviceId":"123456789012","boundAt":1,"lastSeenAt":2},{"deviceId":"bad","boundAt":1,"lastSeenAt":2}]""";

    [TestMethod]
    public async Task SignInIsSignedByThisPcAndSendsTheEmailNormalized()
    {
        using var identity = LanLocalIdentity.CreateFromPrivateKey("test", LanLocalIdentity.GeneratePrivateKey());
        var server = new FakeServer(HttpStatusCode.OK, LicenseJson.Replace("{\"license\"", $"{{\"token\":\"{Token}\",\"email\":\"ana@exemplo.com.br\",\"license\"", StringComparison.Ordinal) + "}");
        using var client = new AccountServiceClient(Server, identity, server, new FixedTime(Now));

        var answer = await client.ActivateAsync(DeviceId, "  Ana@Exemplo.com.BR ", "senha-forte-123", CancellationToken.None);

        Assert.AreEqual(Token, answer.Token);
        Assert.AreEqual(1, answer.Devices.Count, "Seats with an invalid ID are dropped.");
        Assert.AreEqual("/v1/licenses/activate", server.Path);
        Assert.IsNull(server.Authorization);
        using var body = JsonDocument.Parse(server.Body!);
        var root = body.RootElement;
        Assert.AreEqual("ana@exemplo.com.br", root.GetProperty("email").GetString());
        Assert.AreEqual("senha-forte-123", root.GetProperty("password").GetString());
        Assert.AreEqual(Now.ToUnixTimeSeconds(), root.GetProperty("timestamp").GetInt64());
        Assert.IsTrue(Verifies(identity, root, $"desklume-app-v1\nactivate\n{DeviceId}\n{Now.ToUnixTimeSeconds()}\nana@exemplo.com.br"));
    }

    [TestMethod]
    public async Task VerifySendsTheTokenAndAProofForThatAction()
    {
        using var identity = LanLocalIdentity.CreateFromPrivateKey("test", LanLocalIdentity.GeneratePrivateKey());
        var server = new FakeServer(HttpStatusCode.OK, LicenseJson + "}");
        using var client = new AccountServiceClient(Server, identity, server, new FixedTime(Now));

        await client.VerifyAsync(DeviceId, Token, CancellationToken.None);

        Assert.AreEqual($"Bearer {Token}", server.Authorization);
        using var body = JsonDocument.Parse(server.Body!);
        Assert.IsTrue(Verifies(identity, body.RootElement, $"desklume-app-v1\nverify\n{DeviceId}\n{Now.ToUnixTimeSeconds()}\n"));
        Assert.IsFalse(body.RootElement.TryGetProperty("password", out _));
    }

    [TestMethod]
    public async Task LeavingTheAccountReturnsNoLicense()
    {
        using var identity = LanLocalIdentity.CreateFromPrivateKey("test", LanLocalIdentity.GeneratePrivateKey());
        var server = new FakeServer(HttpStatusCode.OK, """{"status":"signed_out"}""");
        using var client = new AccountServiceClient(Server, identity, server, new FixedTime(Now));

        Assert.IsNull(await client.ReleaseAsync(DeviceId, Token, DeviceId, CancellationToken.None));
        using var body = JsonDocument.Parse(server.Body!);
        Assert.AreEqual(DeviceId, body.RootElement.GetProperty("releaseDeviceId").GetString());
        Assert.IsTrue(Verifies(identity, body.RootElement, $"desklume-app-v1\nrelease\n{DeviceId}\n{Now.ToUnixTimeSeconds()}\n{DeviceId}"));
    }

    [TestMethod]
    public async Task ServerErrorsBecomeClearReasons()
    {
        using var identity = LanLocalIdentity.CreateFromPrivateKey("test", LanLocalIdentity.GeneratePrivateKey());
        (HttpStatusCode Status, string Body, AccountFailure Failure)[] cases =
        [
            (HttpStatusCode.Unauthorized, """{"code":"invalid_credentials"}""", AccountFailure.WrongCredentials),
            (HttpStatusCode.Forbidden, """{"code":"email_not_verified"}""", AccountFailure.EmailNotVerified),
            (HttpStatusCode.Unauthorized, """{"code":"signed_out"}""", AccountFailure.SignedOut),
            (HttpStatusCode.Unauthorized, """{"code":"clock_skew"}""", AccountFailure.ClockSkew),
            (HttpStatusCode.Unauthorized, """{"code":"device_not_verified"}""", AccountFailure.DeviceNotVerified),
            (HttpStatusCode.TooManyRequests, """{"code":"too_many_releases"}""", AccountFailure.TooManyReleases),
            (HttpStatusCode.TooManyRequests, "not json", AccountFailure.RateLimited),
            (HttpStatusCode.BadGateway, "<html>", AccountFailure.ServerUnreachable),
            // A license without a signature is never accepted.
            (HttpStatusCode.OK, """{"license":{"payload":"","signature":""},"devices":[]}""", AccountFailure.ServerUnreachable),
        ];
        foreach (var (status, body, failure) in cases)
        {
            using var client = new AccountServiceClient(Server, identity, new FakeServer(status, body), new FixedTime(Now));
            var exception = await Assert.ThrowsExactlyAsync<AccountServiceException>(() => client.VerifyAsync(DeviceId, Token, CancellationToken.None));
            Assert.AreEqual(failure, exception.Failure, body);
        }
    }

    [TestMethod]
    public async Task ReadsFreeRulesAndRefusesAnInvalidPause()
    {
        using var identity = LanLocalIdentity.CreateFromPrivateKey("test", LanLocalIdentity.GeneratePrivateKey());
        using var policyClient = new AccountServiceClient(Server, identity,
            new FakeServer(HttpStatusCode.OK, """{"version":1,"intervalSeconds":300,"pauseSeconds":[10,20],"resetAfterIdleHours":24}"""), new FixedTime(Now));
        var policy = await policyClient.GetFreePolicyAsync(CancellationToken.None);
        Assert.AreEqual("10,20", string.Join(',', policy.PauseSeconds));

        using var pauseClient = new AccountServiceClient(Server, identity, new FakeServer(HttpStatusCode.OK, """{"pauseNumber":2,"pauseSeconds":20}"""), new FixedTime(Now));
        Assert.AreEqual((2, 20), await pauseClient.ReportPauseAsync(DeviceId, CancellationToken.None));

        using var badClient = new AccountServiceClient(Server, identity, new FakeServer(HttpStatusCode.OK, """{"pauseNumber":2,"pauseSeconds":99999}"""), new FixedTime(Now));
        await Assert.ThrowsExactlyAsync<AccountServiceException>(() => badClient.ReportPauseAsync(DeviceId, CancellationToken.None));
    }

    [TestMethod]
    public void RefusesAServerWithoutHttps()
    {
        using var identity = LanLocalIdentity.CreateFromPrivateKey("test", LanLocalIdentity.GeneratePrivateKey());
        Assert.ThrowsExactly<ArgumentException>(() => new AccountServiceClient(new Uri("http://remote.example.com"), identity).Dispose());
        new AccountServiceClient(new Uri("http://127.0.0.1:8787"), identity).Dispose();
    }

    private static bool Verifies(LanLocalIdentity identity, JsonElement body, string text)
    {
        using var key = identity.Certificate.GetECDsaPublicKey()!;
        return key.VerifyData(Encoding.UTF8.GetBytes(text), Convert.FromBase64String(body.GetProperty("signature").GetString()!), HashAlgorithmName.SHA256);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeServer(HttpStatusCode status, string answer) : HttpMessageHandler
    {
        public string? Path { get; private set; }

        public string? Body { get; private set; }

        public string? Authorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Path = request.RequestUri!.AbsolutePath;
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
