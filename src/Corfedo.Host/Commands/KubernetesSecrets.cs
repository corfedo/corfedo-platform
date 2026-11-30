using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Contracts.Execution;

namespace Corfedo.Host.Commands;

/// <summary>
/// Creates Secrets in the pod's namespace through the Kubernetes API with the pod's service account: the API server at
/// <c>KUBERNETES_SERVICE_HOST</c> and <c>KUBERNETES_SERVICE_PORT</c>, and the bearer token, the cluster CA and the namespace from the
/// service account directory. The cluster CA is the only trusted root. It only creates: a Secret that exists is neither read nor changed,
/// so the service account needs only the <c>create</c> verb on Secrets.
/// </summary>
public sealed class KubernetesSecrets : IDisposable
{
    public const string ServiceAccountDirectory = "/var/run/secrets/kubernetes.io/serviceaccount";

    private readonly HttpClient _client;
    private readonly X509Certificate2Collection _roots;
    private readonly string _namespace;

    private KubernetesSecrets(HttpClient client, X509Certificate2Collection roots, string @namespace) =>
        (_client, _roots, _namespace) = (client, roots, @namespace);

    public static KubernetesSecrets InCluster(string serviceAccountDirectory, string? host, string? port)
    {
        if (string.IsNullOrEmpty(host) || !int.TryParse(port, out var portNumber))
            throw new OperationFailure(FailureCode.FailedPrecondition,
                "KUBERNETES_SERVICE_HOST and KUBERNETES_SERVICE_PORT are not set. --kubernetes-secrets runs in a Kubernetes pod.");
        string Mounted(string name)
        {
            var path = Path.Combine(serviceAccountDirectory, name);
            return File.Exists(path) ? path
                : throw new OperationFailure(FailureCode.FailedPrecondition, $"{path} is missing. The pod needs its service account token mounted.");
        }

        var token = File.ReadAllText(Mounted("token")).Trim();
        var @namespace = File.ReadAllText(Mounted("namespace")).Trim();
        var roots = new X509Certificate2Collection();
        roots.ImportFromPemFile(Mounted("ca.crt"));
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            SslOptions = { RemoteCertificateValidationCallback = (_, certificate, chain, errors) => Trusted(roots, certificate, chain, errors) }
        };
        var client = new HttpClient(handler) { BaseAddress = new UriBuilder(Uri.UriSchemeHttps, host, portNumber).Uri };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new KubernetesSecrets(client, roots, @namespace);
    }

    /// <summary>Creates the <c>Opaque</c> Secret <paramref name="name"/>; false when one of that name exists (409 Conflict).</summary>
    public async Task<bool> CreateAsync(string name, IReadOnlyDictionary<string, string> labels, IReadOnlyDictionary<string, byte[]> data,
        CancellationToken cancellationToken)
    {
        var secret = new
        {
            apiVersion = "v1",
            kind = "Secret",
            metadata = new { name, labels },
            type = "Opaque",
            data = data.ToDictionary(x => x.Key, x => Convert.ToBase64String(x.Value))
        };
        using var response = await _client.PostAsJsonAsync($"api/v1/namespaces/{Uri.EscapeDataString(_namespace)}/secrets", secret, cancellationToken);
        if (response.IsSuccessStatusCode) return true;
        if (response.StatusCode == HttpStatusCode.Conflict) return false;
        // The response body is not reported: an admission webhook may echo the submitted data in its message.
        var (code, explanation) = (int)response.StatusCode switch
        {
            401 => (FailureCode.Unauthenticated, "the API did not accept the service account token"),
            403 => (FailureCode.PermissionDenied, "the service account may not create Secrets in this namespace"),
            400 or 422 => (FailureCode.InvalidArgument, "the API or an admission webhook rejected the Secret"),
            >= 300 and < 400 => (FailureCode.Unavailable, "the API answered with a redirect, which the command does not follow"),
            _ => (FailureCode.Unavailable, "the API did not accept the request")
        };
        throw new OperationFailure(code, $"The Kubernetes API did not create Secret {name} in namespace {_namespace}: {(int)response.StatusCode}, {explanation}.");
    }

    // The server certificate chains to the cluster CA, with the intermediates the handshake presented, and is valid for server
    // authentication; a name mismatch or a missing certificate fails before the chain is built.
    private static bool Trusted(X509Certificate2Collection roots, X509Certificate? certificate, X509Chain? handshake, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
            return false;
        using var presented = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        if (handshake is not null)
        {
            chain.ChainPolicy.ExtraStore.AddRange(handshake.ChainPolicy.ExtraStore);
            foreach (var element in handshake.ChainElements.Skip(1))
                chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }

        return chain.Build(presented);
    }

    public void Dispose()
    {
        _client.Dispose();
        foreach (var root in _roots) root.Dispose();
    }
}
