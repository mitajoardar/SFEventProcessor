using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace LoanEventProcessor.Authentication;

/// <summary>
/// Performs the OAuth2 JWT Bearer flow by hand: builds and signs a JWT
/// assertion with the RSA private key from a <c>.pfx</c> certificate, then
/// exchanges it for a Salesforce access token + instance URL.
/// </summary>
internal sealed class JwtBearerAuthClient : ISalesforceAuthClient
{
    private readonly HttpClient _httpClient;
    private readonly Config _config;

    public JwtBearerAuthClient(HttpClient httpClient, Config config)
    {
        _httpClient = httpClient;
        _config = config;
    }

    public async Task<SalesforceSession> LoginAsync(CancellationToken ct)
    {
        var assertion = BuildSignedAssertion();

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
            ["assertion"] = assertion
        };

        using var response = await _httpClient.PostAsync(
            $"{_config.LoginUrl}/services/oauth2/token", new FormUrlEncodedContent(form), ct);

        var body = await response.Content.ReadAsStringAsync(ct);
        response.EnsureSuccessStatusCode();

        var json = JsonNode.Parse(body)!.AsObject();
        var accessToken = json["access_token"]!.GetValue<string>();
        var instanceUrl = json["instance_url"]!.GetValue<string>();

        Console.WriteLine($"[auth] Connected to {instanceUrl} as {_config.Username}");

        return new SalesforceSession(accessToken, instanceUrl);
    }

    private string BuildSignedAssertion()
    {
        var header = new JsonObject { ["alg"] = "RS256" };
        var claims = new JsonObject
        {
            ["iss"] = _config.ClientId,
            ["sub"] = _config.Username,
            ["aud"] = _config.LoginUrl,
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeSeconds()
        };

        var headerSegment = Base64UrlEncode(Encoding.UTF8.GetBytes(header.ToJsonString()));
        var claimsSegment = Base64UrlEncode(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var signingInput = $"{headerSegment}.{claimsSegment}";

        using var certificate = new X509Certificate2(
            _config.JwtPrivateKeyPath!,
            _config.JwtPrivateKeyPassword,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);

        using var rsa = certificate.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("[auth] Certificate does not contain an RSA private key.");

        var signature = rsa.SignData(
            Encoding.UTF8.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var signatureSegment = Base64UrlEncode(signature);

        return $"{signingInput}.{signatureSegment}";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>The authenticated Salesforce session captured once at startup.</summary>
internal sealed record SalesforceSession(string AccessToken, string InstanceUrl);
