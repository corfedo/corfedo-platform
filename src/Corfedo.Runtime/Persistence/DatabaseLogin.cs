using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Corfedo.Runtime.Persistence;

/// <summary>
/// A database login: a connection string and, when one is configured, the file that holds its password. Configuration names both by the
/// connection's name: <c>ConnectionStrings:{name}</c> and <c>Database:PasswordFiles:{name}</c>. With a file, the connection string carries
/// neither a password nor a Passfile.
/// <para>
/// Every connection of the login comes from a data source of <see cref="DatabasePools"/>: a pool of the process or an unpooled data source
/// (<see cref="DatabasePools.Unpooled"/>). The data source reads the file when a new physical connection authenticates with a password, so
/// a pooled connection is reused without reading it and a replaced file reaches the connections opened afterwards. One trailing line break
/// of the file is not part of the password. A file that is missing, unreadable or empty fails that authentication
/// (<see cref="DatabasePasswordFileException"/>). When the server asks for no password, as with trust or certificate authentication, the
/// file is not read and such a file does not fail the connection.
/// </para>
/// </summary>
public sealed class DatabaseLogin
{
    /// <summary>The section whose key per connection name is the file that holds the connection's password.</summary>
    public const string PasswordFiles = "Database:PasswordFiles";

    private readonly string? _passwordFileKey;

    /// <summary>A login whose connection string is complete.</summary>
    public DatabaseLogin(string connectionString) => ConnectionString = connectionString;

    /// <summary>The login of the connection named <paramref name="name"/> in configuration, with its password file when one is set.</summary>
    public DatabaseLogin(string name, string connectionString, string? passwordFile) : this(connectionString)
    {
        if (string.IsNullOrWhiteSpace(passwordFile)) return;
        _passwordFileKey = $"{PasswordFiles}:{name}";
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        if (settings.Password is not null || settings.Passfile is not null)
            throw new InvalidOperationException(
                $"ConnectionStrings:{name} sets a password or a Passfile while {_passwordFileKey} names a password file; set only one of them.");
        PasswordFile = passwordFile;
    }

    public string ConnectionString { get; }

    /// <summary>The file that holds the password, or null when the connection string is complete.</summary>
    public string? PasswordFile { get; }

    /// <summary>The login of the connection named <paramref name="name"/>, or null when its connection string is not set.</summary>
    public static DatabaseLogin? Read(IConfiguration configuration, string name) =>
        configuration[$"ConnectionStrings:{name}"] is { } connectionString && !string.IsNullOrWhiteSpace(connectionString)
            ? new(name, connectionString, configuration[$"{PasswordFiles}:{name}"]) : null;

    /// <summary>
    /// Makes the data source of <paramref name="builder"/> read the password file whenever a new physical connection authenticates with a
    /// password.
    /// </summary>
    internal void UsePasswordFile(NpgsqlDataSourceBuilder builder)
    {
        if (PasswordFile is { } file)
            builder.UsePasswordProvider(_ => ReadPassword(file),
                async (_, cancellationToken) => await ReadPasswordAsync(file, cancellationToken));
    }

    private string ReadPassword(string file)
    {
        try
        {
            return Password(file, File.ReadAllText(file));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(file, error);
        }
    }

    private async ValueTask<string> ReadPasswordAsync(string file, CancellationToken cancellationToken)
    {
        try
        {
            return Password(file, await File.ReadAllTextAsync(file, cancellationToken));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(file, error);
        }
    }

    private string Password(string file, string content)
    {
        var password = content.EndsWith("\r\n", StringComparison.Ordinal) ? content[..^2] : content.EndsWith('\n') ? content[..^1] : content;
        return password.Length > 0 ? password
            : throw new DatabasePasswordFileException($"The database password file {file} ({_passwordFileKey}) is empty.");
    }

    private DatabasePasswordFileException Unreadable(string file, Exception error) =>
        new($"The database password file {file} ({_passwordFileKey}) cannot be read: {error.Message}", error);
}

/// <summary>
/// A password file that supplied no password when a connection authenticated. The message names the file, its setting and the reason, and
/// never the file's content, so a caller that keeps exception details out of its log may log it. Npgsql reports the failed connection
/// attempt with this exception as an inner exception.
/// </summary>
public sealed class DatabasePasswordFileException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
    /// <summary>The password file failure that caused <paramref name="error"/>, or null when none did.</summary>
    public static DatabasePasswordFileException? CauseOf(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is DatabasePasswordFileException cause) return cause;
        return null;
    }
}
