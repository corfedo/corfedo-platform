using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Corfedo.Runtime.Persistence.Storage;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Corfedo.Testing.Containers;

/// <summary>
/// One S3-compatible server per test process. By default a Silo container; <c>CORFEDO_TEST_S3_ENDPOINT</c>, <c>_ACCESS_KEY</c>,
/// <c>_SECRET_KEY</c> and <c>_REGION</c> point the tests at another server instead, so the same suite qualifies it. Every test gets a
/// bucket of its own.
/// </summary>
public sealed class S3TestServer
{
    private const string Region = "us-east-1";
    private static readonly Lazy<Task<S3TestServer>> Shared = new(StartAsync);
    private readonly string _credentials;

    private S3TestServer(string endpoint, string accessKey, string secretKey, string region)
    {
        Endpoint = endpoint; AccessKey = accessKey; SecretKey = secretKey; ServerRegion = region;
        _credentials = Path.Combine(Path.GetTempPath(), $"corfedo-s3-{Guid.NewGuid():N}.json");
        File.WriteAllText(_credentials, $$"""{"access_key":"{{accessKey}}","secret_key":"{{secretKey}}"}""");
        Admin = new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey),
            new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true, AuthenticationRegion = region });
    }

    public string Endpoint { get; }
    public string AccessKey { get; }
    public string SecretKey { get; }
    public string ServerRegion { get; }
    /// <summary>A client with the server's credentials, for preparing and inspecting buckets.</summary>
    public IAmazonS3 Admin { get; }

    public static Task<S3TestServer> GetAsync() => Shared.Value;

    /// <summary>Creates an empty bucket and returns storage settings for it, with the prefix given.</summary>
    public async Task<StorageOptions> CreateBucketAsync(string prefix = "", string? credentialsFile = null)
    {
        var bucket = "corfedo-test-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        await Admin.PutBucketAsync(new PutBucketRequest { BucketName = bucket });
        return Options(bucket, prefix, credentialsFile);
    }

    public StorageOptions Options(string bucket, string prefix = "", string? credentialsFile = null) => new()
    {
        Driver = StorageDriver.S3,
        S3 = new() { Bucket = bucket, Prefix = prefix, ServiceUrl = Endpoint, Region = ServerRegion, ForcePathStyle = true, CredentialsFile = credentialsFile ?? _credentials }
    };

    /// <summary>Settings that name the bucket in configuration values, as a host receives them.</summary>
    public static Dictionary<string, string?> Values(StorageOptions options) => new()
    {
        ["Storage:Driver"] = "S3", ["Storage:S3:Bucket"] = options.S3.Bucket,
        ["Storage:S3:Prefix"] = options.S3.Prefix, ["Storage:S3:ServiceUrl"] = options.S3.ServiceUrl, ["Storage:S3:Region"] = options.S3.Region,
        ["Storage:S3:ForcePathStyle"] = options.S3.ForcePathStyle ? "true" : "false", ["Storage:S3:CredentialsFile"] = options.S3.CredentialsFile
    };

    /// <summary>Writes the marker of <paramref name="identity"/> into the namespace of <paramref name="options"/>, as configuration does.</summary>
    public async Task MarkAsync(StorageOptions options, Guid identity)
    {
        var key = options.S3.Prefix.Length == 0 ? StorageKeys.RootIdentityMarker : options.S3.Prefix + "/" + StorageKeys.RootIdentityMarker;
        await Admin.PutObjectAsync(new PutObjectRequest { BucketName = options.S3.Bucket, Key = key, ContentBody = identity.ToString("D") });
    }

    private static async Task<S3TestServer> StartAsync()
    {
        if (Environment.GetEnvironmentVariable("CORFEDO_TEST_S3_ENDPOINT") is { Length: > 0 } endpoint)
            return new(endpoint, Required("CORFEDO_TEST_S3_ACCESS_KEY"), Required("CORFEDO_TEST_S3_SECRET_KEY"),
                Environment.GetEnvironmentVariable("CORFEDO_TEST_S3_REGION") is { Length: > 0 } region ? region : Region);
        var (user, password) = ("corfedo", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
        IContainer container = new ContainerBuilder(TestImages.Silo)
            .WithCommand("server", "/data")
            .WithEnvironment("MINIO_ROOT_USER", user).WithEnvironment("MINIO_ROOT_PASSWORD", password)
            .WithPortBinding(9000, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request.ForPort(9000).ForPath("/minio/health/ready")))
            .Build();
        await container.StartAsync();
        return new($"http://{container.Hostname}:{container.GetMappedPublicPort(9000)}", user, password, Region);
    }

    private static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value
        : throw new InvalidOperationException($"{name} is required with CORFEDO_TEST_S3_ENDPOINT.");
}
