using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using Corfedo.Identity.OAuth.Keys;

namespace Corfedo.Host.Commands;

/// <summary>
/// <c>installation-secrets generate</c>: creates the generated secrets of an installation that are missing and keeps every one that
/// exists. There are three groups: the product secret key directory (<c>install-1.key</c>, 32 random bytes, and <c>active-key</c>, which
/// names it), the issuer's OAuth key set (<c>keys.json</c>, <see cref="OAuthKeys.NewIssuerSet"/>) with the public verification set derived
/// from it (<c>verification.json</c>), and the setup secret (<c>setup-secret</c>, 48 hexadecimal characters). <c>--output DIR</c> writes
/// them as files, <c>--kubernetes-secrets --configuration FILE</c> creates them as Secrets (<see cref="KubernetesSecrets"/>). The command
/// reads no platform configuration and no database, and no secret value reaches its output.
/// </summary>
public static class InstallationSecretsCommand
{
    private const string KeyFile = "install-1.key";
    private const string ActiveKeyFile = "active-key";
    private const string KeySetFile = "keys.json";
    private const string VerificationFile = "verification.json";
    private const string SetupSecretFile = "setup-secret";

    private static readonly JsonSerializerOptions Strict = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private static byte[] Text(string value) => Encoding.UTF8.GetBytes(value + "\n");
    private static byte[] ActiveKey() => Text(Path.GetFileNameWithoutExtension(KeyFile));
    private static byte[] NewSetupSecret() => Text(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)));

    /// <summary>
    /// Writes the missing groups under <paramref name="output"/>: <c>keys/install-1.key</c> and <c>keys/active-key</c>,
    /// <c>oauth/keys.json</c> and <c>oauth/verification.json</c>, and <c>setup-secret</c>. A group whose marker file exists
    /// (<c>keys/active-key</c>, <c>oauth/keys.json</c>, <c>setup-secret</c>) is kept; a missing <c>oauth/verification.json</c> is derived
    /// from the existing key set, and a missing <c>keys/active-key</c> names an existing <c>keys/install-1.key</c>. Each file is written
    /// to a temporary file in its directory and renamed into place without replacing a file; where the operating system has file modes,
    /// files are created with mode 0600 and missing directories with 0700, on Windows with the permissions of their directory.
    /// </summary>
    public static async Task WriteDirectoryAsync(string output, CancellationToken cancellationToken)
    {
        string keys = Path.Combine(output, "keys"), oauth = Path.Combine(output, "oauth");
        foreach (var directory in new[] { output, keys, oauth }) CreateDirectory(directory);

        if (File.Exists(Path.Combine(keys, ActiveKeyFile))) Console.WriteLine("keys: kept.");
        else
        {
            // The key is written before the file that names it, so an interrupted run leaves a key that the next run names.
            if (!File.Exists(Path.Combine(keys, KeyFile)))
                await WriteNewAsync(Path.Combine(keys, KeyFile), RandomNumberGenerator.GetBytes(32), cancellationToken);
            await WriteNewAsync(Path.Combine(keys, ActiveKeyFile), ActiveKey(), cancellationToken);
            Console.WriteLine("keys: created.");
        }

        string keySet = Path.Combine(oauth, KeySetFile), verification = Path.Combine(oauth, VerificationFile);
        if (File.Exists(keySet))
        {
            if (File.Exists(verification)) Console.WriteLine("oauth: kept.");
            else
            {
                await WriteNewAsync(verification, Text(OAuthKeys.PublicSet(await File.ReadAllTextAsync(keySet, cancellationToken))), cancellationToken);
                Console.WriteLine($"oauth: kept, {VerificationFile} derived.");
            }
        }
        else
        {
            if (File.Exists(verification))
                throw new OperationFailure(FailureCode.FailedPrecondition,
                    $"{verification} exists without {keySet}. Restore the key set or remove the verification set.");
            var set = OAuthKeys.NewIssuerSet();
            await WriteNewAsync(keySet, Text(set), cancellationToken);
            await WriteNewAsync(verification, Text(OAuthKeys.PublicSet(set)), cancellationToken);
            Console.WriteLine("oauth: created.");
        }

        var setup = Path.Combine(output, SetupSecretFile);
        if (File.Exists(setup)) Console.WriteLine("setup-secret: kept.");
        else
        {
            await WriteNewAsync(setup, NewSetupSecret(), cancellationToken);
            Console.WriteLine("setup-secret: created.");
        }
    }

    /// <summary>
    /// Creates the Secrets that <paramref name="configurationPath"/> names in the pod's namespace and that do not exist there yet, each of
    /// type <c>Opaque</c> with the configured labels: the keys Secret (<c>install-1.key</c>, <c>active-key</c>), the OAuth Secret
    /// (<c>keys.json</c>, <c>verification.json</c>) and the setup Secret (<c>setup-secret</c>). A Secret the configuration does not name is
    /// not created.
    /// </summary>
    public static async Task CreateKubernetesSecretsAsync(string configurationPath, string serviceAccountDirectory, string? apiHost, string? apiPort,
        CancellationToken cancellationToken)
    {
        var configuration = JsonSerializer.Deserialize<KubernetesSecretsConfiguration>(await File.ReadAllTextAsync(configurationPath, cancellationToken), Strict)
            ?? throw new OperationFailure(FailureCode.InvalidArgument, "A configuration object is required.");
        var requested = new (string? Name, Func<Dictionary<string, byte[]>> Data)[]
        {
            (configuration.KeysSecret, () => new() { [KeyFile] = RandomNumberGenerator.GetBytes(32), [ActiveKeyFile] = ActiveKey() }),
            (configuration.OAuthSecret, () =>
            {
                var set = OAuthKeys.NewIssuerSet();
                return new() { [KeySetFile] = Text(set), [VerificationFile] = Text(OAuthKeys.PublicSet(set)) };
            }),
            (configuration.SetupSecret, () => new() { [SetupSecretFile] = NewSetupSecret() })
        }.Where(x => x.Name is not null).ToArray();
        if (requested.Length == 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "The configuration names none of KeysSecret, OAuthSecret and SetupSecret.");
        if (requested.Any(x => x.Name!.Length == 0) || requested.DistinctBy(x => x.Name).Count() != requested.Length)
            throw new OperationFailure(FailureCode.InvalidArgument, "KeysSecret, OAuthSecret and SetupSecret are distinct, non-empty names.");

        using var api = KubernetesSecrets.InCluster(serviceAccountDirectory, apiHost, apiPort);
        foreach (var (name, data) in requested)
        {
            var created = await api.CreateAsync(name!, configuration.Labels ?? [], data(), cancellationToken);
            Console.WriteLine(created ? $"Secret {name}: created." : $"Secret {name}: exists, kept.");
        }
    }

    private static void CreateDirectory(string path)
    {
        if (Directory.Exists(path)) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task WriteNewAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var file = new FileStream(temporary, options))
            {
                await file.WriteAsync(content, cancellationToken);
                file.Flush(flushToDisk: true);
            }

            if (!Publish(temporary, path))
                throw new OperationFailure(FailureCode.AlreadyExists, $"{path} appeared while the command ran. installation-secrets generate does not replace a file.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
            File.Delete(temporary);
        }
    }

    // Publishes the written temporary file at path without replacing a file there, in one step: on Unix a hard link, which fails with
    // EEXIST when the name exists (the temporary name is removed afterwards); on Windows a move, which refuses an existing target.
    private static bool Publish(string temporary, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                File.Move(temporary, path, overwrite: false);
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                return false;
            }
        }

        if (link(temporary, path) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == AlreadyExists) return false;
        throw new IOException($"Publishing {path} failed ({error}).");
    }

    private const int AlreadyExists = 17;
    [DllImport("libc", SetLastError = true)] private static extern int link(string source, string target);
}

/// <summary>
/// The Secrets <c>installation-secrets generate --kubernetes-secrets</c> creates: the name of each Secret to create (one left out is not
/// created) and the labels every created Secret carries.
/// </summary>
public sealed record KubernetesSecretsConfiguration
{
    public string? KeysSecret { get; init; }
    public string? OAuthSecret { get; init; }
    public string? SetupSecret { get; init; }
    public Dictionary<string, string> Labels { get; init; } = [];
}
