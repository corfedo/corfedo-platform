namespace Corfedo.Data.Entities.Secrets;

public sealed class SecretEnvelope
{
    public Guid SecretId { get; set; }
    public Guid TenantId { get; set; }
    public string Purpose { get; set; } = "";
    public string KeyId { get; set; } = "";
    public byte[] Nonce { get; set; } = [];
    public byte[] Ciphertext { get; set; } = [];
    public byte[] Tag { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class InstallationSecret
{
    public Guid SecretId { get; set; }
    public string Purpose { get; set; } = "";
    public string KeyId { get; set; } = "";
    public byte[] Nonce { get; set; } = [];
    public byte[] Ciphertext { get; set; } = [];
    public byte[] Tag { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A workspace sign-in connection's client secret: written by the Gateway, readable by the authentication role.</summary>
public sealed class SignInSecret
{
    public Guid SecretId { get; set; }
    public Guid TenantId { get; set; }
    public string Purpose { get; set; } = "";
    public string KeyId { get; set; } = "";
    public byte[] Nonce { get; set; } = [];
    public byte[] Ciphertext { get; set; } = [];
    public byte[] Tag { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A provider request verification secret, such as a Slack signing secret: written by the Gateway, readable by the webhooks role.</summary>
public sealed class VerificationSecret
{
    public Guid SecretId { get; set; }
    public Guid TenantId { get; set; }
    public string Purpose { get; set; } = "";
    public string KeyId { get; set; } = "";
    public byte[] Nonce { get; set; } = [];
    public byte[] Ciphertext { get; set; } = [];
    public byte[] Tag { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}
