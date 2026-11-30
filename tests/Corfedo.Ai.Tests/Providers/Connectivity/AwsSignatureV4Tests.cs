using System.Globalization;
using System.Text;
using System.Text.Json;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Tests.Providers.Connectivity;

public sealed class AwsSignatureV4Tests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string Suite = Path.Combine(AppContext.BaseDirectory, "Providers", "Connectivity", "AwsSignatureV4Suite");

    public static TheoryData<string> Cases() => [.. Directory.GetDirectories(Suite).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal)];

    // Each case of AWS's suite gives a request and its expected canonical request, string to sign and signature.
    [Theory]
    [MemberData(nameof(Cases))]
    public void Signatures_match_the_aws_test_suite(string name)
    {
        var directory = Path.Combine(Suite, name);
        using var context = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "context.json")));
        var root = context.RootElement;
        var (method, target, headers, body) = Parse(File.ReadAllText(Path.Combine(directory, "request.txt")));
        var payloadHash = AwsSignatureV4.Hash(Encoding.UTF8.GetBytes(body));
        if (root.GetProperty("sign_body").GetBoolean()) headers.Add(new("X-Amz-Content-Sha256", payloadHash));
        var query = target.IndexOf('?', StringComparison.Ordinal);
        var credentials = root.GetProperty("credentials");

        var signature = AwsSignatureV4.Sign(new()
            {
                Method = method, Path = query < 0 ? target : target[..query], Query = query < 0 ? "" : target[(query + 1)..], Headers = headers,
                PayloadHash = payloadHash
            }, credentials.GetProperty("access_key_id").GetString()!, credentials.GetProperty("secret_access_key").GetString()!,
            root.GetProperty("region").GetString()!, root.GetProperty("service").GetString()!,
            DateTimeOffset.Parse(root.GetProperty("timestamp").GetString()!, CultureInfo.InvariantCulture));

        Assert.Equal(File.ReadAllText(Path.Combine(directory, "header-canonical-request.txt")), signature.CanonicalRequest);
        Assert.Equal(File.ReadAllText(Path.Combine(directory, "header-string-to-sign.txt")), signature.StringToSign);
        Assert.Equal(File.ReadAllText(Path.Combine(directory, "header-signature.txt")).Trim(), signature.Signature);
    }

    // A signed provider request carries the date and a signature over its host, its path as sent (encoded again) and its body.
    [Fact]
    public async Task Provider_requests_are_signed_over_their_sent_path_and_buffered_body()
    {
        var time = new FixedTime(new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero));
        var key = new AiProviderAwsAccessKey { AccessKeyId = "AKIDEXAMPLE", SecretAccessKey = "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY" };
        var authenticator = ProviderAuthentication.ForModelCalls(new BedrockProviderSettings { Region = "eu-central-1" },
            AiProviderProtocolKind.OpenAiResponses, new() { Id = Guid.NewGuid(), Credential = key }, new EntraTokens(new ProviderHttp(new HttpClientHandler()), new ProviderEgress()),
            new GoogleTokens(new ProviderHttp(new HttpClientHandler()), new ProviderEgress()), time);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://bedrock-runtime.eu-central-1.amazonaws.com/model/a%3Ab/invoke?b=2&a=1")
        {
            Content = new StreamContent(new MemoryStream("""{"input":"hi"}"""u8.ToArray()))
        };
        request.Content.Headers.ContentType = new("application/json");

        await authenticator.AuthenticateAsync(request, Ct);

        Assert.Equal("20261031T120000Z", request.Headers.GetValues("x-amz-date").Single());
        Assert.Equal("application/json", request.Content.Headers.ContentType!.MediaType);
        var expected = AwsSignatureV4.Sign(new()
        {
            Method = "POST", Path = "/model/a%3Ab/invoke", Query = "b=2&a=1", Headers = [new("host", "bedrock-runtime.eu-central-1.amazonaws.com")],
            PayloadHash = AwsSignatureV4.Hash("""{"input":"hi"}"""u8)
        }, key.AccessKeyId, key.SecretAccessKey, "eu-central-1", "bedrock", time.GetUtcNow());
        Assert.Contains("/model/a%253Ab/invoke\na=1&b=2\n", expected.CanonicalRequest, StringComparison.Ordinal);
        Assert.Equal(expected.Authorization, request.Headers.GetValues("Authorization").Single());
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20261031/eu-central-1/bedrock/aws4_request, SignedHeaders=host;x-amz-date, ",
            expected.Authorization, StringComparison.Ordinal);
        Assert.Equal("""{"input":"hi"}""", await request.Content.ReadAsStringAsync(Ct));
    }

    // request.txt: the request line, headers (an indented line continues the previous value), a blank line and the body.
    private static (string Method, string Target, List<KeyValuePair<string, string>> Headers, string Body) Parse(string text)
    {
        var lines = text.Split('\n');
        var requestLine = lines[0];
        var method = requestLine[..requestLine.IndexOf(' ', StringComparison.Ordinal)];
        var target = requestLine[(method.Length + 1)..requestLine.LastIndexOf(" HTTP/", StringComparison.Ordinal)];
        var headers = new List<KeyValuePair<string, string>>();
        var index = 1;
        for (; index < lines.Length && lines[index].Length > 0; index++)
        {
            if (lines[index][0] is ' ' or '\t') headers[^1] = new(headers[^1].Key, headers[^1].Value + "\n" + lines[index]);
            else
            {
                var colon = lines[index].IndexOf(':', StringComparison.Ordinal);
                headers.Add(new(lines[index][..colon], lines[index][(colon + 1)..]));
            }
        }
        return (method, target, headers, string.Join('\n', lines.Skip(index + 1)));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
