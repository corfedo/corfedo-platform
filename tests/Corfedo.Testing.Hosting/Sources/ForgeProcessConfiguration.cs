namespace Corfedo.Testing.Hosting.Sources;

public sealed record ForgeProcessConfiguration
{
    public required string ApiOrigin { get; init; }
    public required string RootCertificate { get; init; }
    public required string EncryptionKey { get; init; }
    public override string ToString() => "ForgeProcessConfiguration { [redacted] }";
}
