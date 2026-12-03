using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IPC.Gateway.Ai;

public sealed partial class AiProviderClient
{
    private static readonly Uri GoogleTokenEndpoint = new("https://oauth2.googleapis.com/token");

    private async Task AuthenticateAsync(AiModelConnection connection, HttpRequestMessage request, byte[] payload, CancellationToken token)
    {
        string secret = connection.Secret.Trim();
        if (connection.AuthType != "none" && (secret.Length == 0 || secret.Length > 64 * 1024))
            throw new AiProviderException("缺少模型服务凭据，或凭据格式无效。");
        try
        {
            switch (connection.AuthType)
            {
                case "none":
                    return;
                case "bearer":
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                    return;
                case "api-key":
                    request.Headers.Add(connection.Protocol == "gemini" ? "x-goog-api-key" : "x-api-key", secret);
                    return;
                case "azure-api-key":
                    request.Headers.Add("api-key", secret);
                    return;
                case "google-oauth":
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GoogleAccessTokenAsync(secret, token));
                    return;
                case "aws-sigv4":
                    SignBedrockRequest(connection, secret, request, payload);
                    return;
                default:
                    throw new AiProviderException("不支持此模型服务鉴权方式。");
            }
        }
        catch (FormatException)
        {
            throw new AiProviderException("模型服务凭据格式无效。");
        }
    }

    private async Task<string> GoogleAccessTokenAsync(string secret, CancellationToken token)
    {
        if (!secret.StartsWith('{'))
            return secret;

        using JsonDocument credentials = ParseJson(secret, "Google OAuth 凭据 JSON 无效。");
        var root = credentials.RootElement;
        var fields = Text(root, "type") switch
        {
            "service_account" => new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = SignGoogleAssertion(root)
            },
            "authorized_user" => new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = RequiredCredential(root, "client_id"),
                ["client_secret"] = RequiredCredential(root, "client_secret"),
                ["refresh_token"] = RequiredCredential(root, "refresh_token")
            },
            _ => throw new AiProviderException("Google OAuth 凭据类型必须为服务账号或已授权用户。")
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, GoogleTokenEndpoint)
        {
            Content = new FormUrlEncodedContent(fields)
        };
        using var response = await SendAsync(request, token);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var result = await ReadJsonAsync(stream, 64 * 1024, token);
        return Text(result.RootElement, "access_token") is { Length: > 0 } accessToken
            ? accessToken
            : throw new AiProviderException("Google OAuth 未返回访问令牌。");
    }

    private static string SignGoogleAssertion(JsonElement credentials)
    {
        string clientEmail = RequiredCredential(credentials, "client_email");
        string privateKey = RequiredCredential(credentials, "private_key");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        string claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = clientEmail,
            aud = GoogleTokenEndpoint.AbsoluteUri,
            scope = "https://www.googleapis.com/auth/cloud-platform",
            iat = now,
            exp = now + 3600
        }));
        string input = header + "." + claims;
        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(privateKey);
            return input + "." + Base64Url(rsa.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            throw new AiProviderException("Google 服务账号私钥无效。");
        }
    }

    private static string RequiredCredential(JsonElement credentials, string key) =>
        Text(credentials, key) is { Length: > 0 } value ? value : throw new AiProviderException("模型服务凭据缺少必填字段。");

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void SignBedrockRequest(
        AiModelConnection connection,
        string secret,
        HttpRequestMessage request,
        byte[] payload)
    {
        string? accessKeyId = Option(connection, "accessKeyId");
        string? sessionToken = null;
        if (secret.StartsWith('{'))
        {
            using var credentials = ParseJson(secret, "AWS 凭据 JSON 无效。");
            accessKeyId = Text(credentials.RootElement, "accessKeyId") ?? Text(credentials.RootElement, "AccessKeyId");
            sessionToken = Text(credentials.RootElement, "sessionToken") ?? Text(credentials.RootElement, "SessionToken");
            secret = Text(credentials.RootElement, "secretAccessKey") ?? Text(credentials.RootElement, "SecretAccessKey") ?? "";
        }
        if (string.IsNullOrEmpty(accessKeyId) || accessKeyId.Any(value => !char.IsAsciiLetterOrDigit(value))
            || string.IsNullOrEmpty(secret))
            throw new AiProviderException("AWS 凭据必须包含 accessKeyId 和 secretAccessKey。");

        Uri endpoint = request.RequestUri!;
        string? region = Option(connection, "region");
        if (region is null)
        {
            string[] hostParts = endpoint.Host.Split('.');
            if (hostParts.Length >= 4 && hostParts[0] is "bedrock-runtime" or "bedrock-runtime-fips")
                region = hostParts[1];
        }
        if (string.IsNullOrEmpty(region) || region.Length > 32
            || region.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
            throw new AiProviderException("AWS Bedrock 需要有效的 region。");

        DateTime now = DateTime.UtcNow;
        string timestamp = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string service = "bedrock";
        string scope = $"{date}/{region}/{service}/aws4_request";
        string payloadHash = Hex(SHA256.HashData(payload));
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = endpoint.IsDefaultPort ? endpoint.IdnHost : $"{endpoint.IdnHost}:{endpoint.Port}",
            ["x-amz-content-sha256"] = payloadHash,
            ["x-amz-date"] = timestamp
        };
        if (!string.IsNullOrWhiteSpace(sessionToken))
            headers["x-amz-security-token"] = sessionToken.Trim();
        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);

        // AWS signs the URI-encoded path again; encoded slashes in an ARN remain part of a single path segment.
        string path = string.Join("/", endpoint.AbsolutePath.Split('/').Select(Uri.EscapeDataString));
        string headerNames = string.Join(";", headers.Keys);
        string canonicalHeaders = string.Concat(headers.Select(header => $"{header.Key}:{header.Value}\n"));
        string canonicalRequest = $"POST\n{path}\n\n{canonicalHeaders}\n{headerNames}\n{payloadHash}";
        string stringToSign = $"AWS4-HMAC-SHA256\n{timestamp}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)))}";
        byte[] signingKey = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + secret), date), region), service), "aws4_request");
        string signature = Hex(Hmac(signingKey, stringToSign));
        request.Headers.Authorization = new AuthenticationHeaderValue("AWS4-HMAC-SHA256",
            $"Credential={accessKeyId}/{scope}, SignedHeaders={headerNames}, Signature={signature}");
    }

    private static byte[] Hmac(byte[] key, string value) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));

    private static string Hex(byte[] value) => Convert.ToHexStringLower(value);
}
