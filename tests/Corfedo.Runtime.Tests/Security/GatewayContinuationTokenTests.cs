using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Security;

namespace Corfedo.Runtime.Tests.Security;

[Trait("Category", "Unit")]
public sealed class GatewayContinuationTokenTests
{
    // The token round-trips only a signed position between independent instances sharing installation keys; maximum key IDs still fit the small token bound.
    [Theory]
    [InlineData(1)] [InlineData(128)]
    public void Tokens_are_small_and_work_across_restarted_instances(int keyLength)
    {
        var material = RandomNumberGenerator.GetBytes(32); var id = new string('a', keyLength); var caller = Caller(); var checkpoint = Position();
        using var first = new SecretEncryption(id, new Dictionary<string, byte[]> { [id] = material });
        using var second = new SecretEncryption(id, new Dictionary<string, byte[]> { [id] = material });
        var token = Tokens(first, caller).Create(checkpoint);
        Assert.InRange(token.Length, 1, GatewayContinuationTokens.MaximumTokenCharacters);
        AssertPosition(checkpoint, Tokens(second, caller with { Provenance = caller.Provenance with { CorrelationId = Guid.NewGuid() } }).Validate(token, Now));
        Assert.Equal(3 + keyLength + 48 + checkpoint.Position.Length + 32, Decode(token).Length);
        Assert.DoesNotContain(caller.TenantId.ToString("D"), token, StringComparison.Ordinal);
    }

    // Tenant, actor and continuity are authenticated inputs; changing any one rejects the token before disclosing the position.
    [Theory]
    [InlineData("tenant")] [InlineData("actor")] [InlineData("continuity")]
    public void Tokens_cannot_cross_invocation_bindings(string field)
    {
        using var keys = Keys(); var caller = Caller(); var tokens = Tokens(keys, caller); var token = tokens.Create(Position());
        var changed = field switch { "tenant" => caller with { TenantId = Guid.NewGuid() }, "actor" => caller with { ActorId = Guid.NewGuid() }, _ => caller with { ContinuityId = Guid.NewGuid() } };
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => Tokens(keys, changed).Validate(token, Now)).Code);
    }

    [Fact]
    public void A_narrowed_selection_cannot_continue_a_cursor()
    {
        using var keys = Keys(); var caller = Caller();
        var token = Tokens(keys, caller).Create(Position());
        var narrowed = caller with { Selection = new()
        {
            Repositories = new() { Mode = Corfedo.Contracts.Authorization.ResourceSelectionMode.Only, Ids = [1, 2] }
        } };
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => Tokens(keys, narrowed).Validate(token, Now)).Code);
    }

    // Malformed lengths/encoding, unknown versions/keys, modified identifiers and forged MACs all use the same bounded invalid-token failure.
    [Fact]
    public void Malformed_and_modified_tokens_fail_closed()
    {
        using var keys = Keys(); var caller = Caller(); var tokens = Tokens(keys, caller); var token = tokens.Create(Position());
        var raw = Decode(token); var candidates = new List<string> { "", "!", token + "=", " " + token, new('a', GatewayContinuationTokens.MaximumTokenCharacters + 1), Encode(raw[..^1]) };
        foreach (var position in new[] { 0, 1, 2, 3 + raw[2], raw.Length - 1 })
        { var modified = raw.ToArray(); modified[position] ^= 1; candidates.Add(Encode(modified)); }
        foreach (var candidate in candidates)
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => tokens.Validate(candidate, Now)).Code);
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => tokens.Create(Position() with { Position = [] })).Code);
        Assert.Equal(FailureCode.Unauthenticated, Assert.Throws<OperationFailure>(() => Tokens(keys, caller with { ContinuityId = Guid.Empty }).Validate(token, Now)).Code);
    }

    // Rotation signs new tokens with the active key while retained old keys validate existing positions; removing a required old key explicitly invalidates its tokens.
    [Fact]
    public void Rotation_keeps_old_tokens_valid_only_while_their_key_is_retained()
    {
        var oldKey = RandomNumberGenerator.GetBytes(32); var newKey = RandomNumberGenerator.GetBytes(32); var caller = Caller(); var checkpoint = Position();
        using var original = new SecretEncryption("old", new Dictionary<string, byte[]> { ["old"] = oldKey });
        using var rotated = new SecretEncryption("new", new Dictionary<string, byte[]> { ["old"] = oldKey, ["new"] = newKey });
        using var retired = new SecretEncryption("new", new Dictionary<string, byte[]> { ["new"] = newKey });
        var token = Tokens(original, caller).Create(checkpoint); var next = Tokens(rotated, caller);
        AssertPosition(checkpoint, next.Validate(token, Now));
        var current = next.Create(checkpoint); Assert.Equal("new", Encoding.ASCII.GetString(Decode(current), 3, 3));
        AssertPosition(checkpoint, Tokens(retired, caller).Validate(current, Now));
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => Tokens(retired, caller).Validate(token, Now)).Code);
    }

    // An independently computed HKDF/HMAC matches the token, while a MAC made directly with the AES key is rejected; signing does not raise the secret plaintext cap.
    [Fact]
    public void Standard_mac_uses_a_purpose_separated_key_and_preserves_encryption_limits()
    {
        var master = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray(); var caller = Caller();
        using var keys = new SecretEncryption("test", new Dictionary<string, byte[]> { ["test"] = master }); var tokens = Tokens(keys, caller);
        var raw = Decode(tokens.Create(Position())); var header = raw[..^32];
        var input = header.Concat(caller.TenantId.ToByteArray(bigEndian: true)).Concat(caller.ActorId.ToByteArray(bigEndian: true))
            .Concat(caller.ContinuityId.ToByteArray(bigEndian: true)).Concat(SHA256.HashData(new byte[8])).ToArray();
        var derived = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, "Corfedo.KeyDerivation.v1"u8.ToArray(), "Corfedo.Gateway.Continuation.v1"u8.ToArray());
        Assert.Equal(HMACSHA256.HashData(derived, input), raw[^32..]);
        var forged = header.Concat(HMACSHA256.HashData(master, input)).ToArray();
        Assert.Throws<OperationFailure>(() => tokens.Validate(Encode(forged), Now));
        Assert.Throws<ArgumentException>(() => keys.Encrypt(Guid.NewGuid(), null, "bounded-secret", new byte[65537]));
        CryptographicOperations.ZeroMemory(derived);
    }

    [Fact]
    public void Expiry_has_a_distinct_code_and_lifetime_and_position_are_bounded()
    {
        using var keys = Keys();
        var caller = Caller();
        var tokens = Tokens(keys, caller);
        var value = Position();
        var token = tokens.Create(value);
        AssertPosition(value, tokens.Validate(token, value.ExpiresAt.AddTicks(-1)));
        Assert.Equal(FailureCode.ContinuationExpired, Assert.Throws<OperationFailure>(() => tokens.Validate(token, value.ExpiresAt)).Code);
        Assert.Throws<OperationFailure>(() => tokens.Create(value with { ExpiresAt = Now.AddSeconds(901) }));
        Assert.Throws<OperationFailure>(() => tokens.Create(value with { IntentHash = [1] }));
        Assert.Throws<OperationFailure>(() => tokens.Create(value with { Position = new byte[GatewayContinuationTokens.MaximumPositionBytes + 1] }));
        var maximum = value with { Position = new byte[GatewayContinuationTokens.MaximumPositionBytes] };
        AssertPosition(maximum, tokens.Validate(tokens.Create(maximum), Now));
    }

    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    private static ReadContinuation Position() => new()
    {
        Kind = ReadContinuationKind.Search, IssuedAt = Now, ExpiresAt = Now.AddMinutes(15),
        IntentHash = RandomNumberGenerator.GetBytes(32), Position = [1, 2, 3]
    };
    private static void AssertPosition(ReadContinuation expected, ReadContinuation actual)
    {
        Assert.Equal(expected.Kind, actual.Kind);
        Assert.Equal(expected.IssuedAt, actual.IssuedAt);
        Assert.Equal(expected.ExpiresAt, actual.ExpiresAt);
        Assert.Equal(expected.IntentHash, actual.IntentHash);
        Assert.Equal(expected.Position, actual.Position);
    }

    private static InvocationAuthority Caller() => new() { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), TenantId = Guid.NewGuid(), ActorId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser, CredentialReference = Guid.NewGuid() } };
    private static GatewayContinuationTokens Tokens(SecretEncryption keys, InvocationAuthority caller) =>
        new(keys, Corfedo.Testing.Execution.ActorOperation.Context(caller));
    private static SecretEncryption Keys() => new("test", new Dictionary<string, byte[]> { ["test"] = RandomNumberGenerator.GetBytes(32) });
    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] Decode(string token)
    { var value = token.Replace('-', '+').Replace('_', '/'); return Convert.FromBase64String(value.PadRight((value.Length + 3) / 4 * 4, '=')); }
}
