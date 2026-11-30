using Google.Protobuf;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Engine;

[Trait("Category", "Unit")]
public sealed class EngineGuidTests
{
    [Fact]
    public void Uuids_use_Rfc4122_byte_order()
    {
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var bytes = ByteString.CopyFrom(Convert.FromHexString("00112233445566778899AABBCCDDEEFF"));
        Assert.Equal(bytes, EngineGuid.ToBytes(id));
        Assert.Equal(id, EngineGuid.FromBytes(bytes));
        Assert.True(EngineGuid.TryFromBytes(bytes, out var decoded));
        Assert.Equal(id, decoded);
    }

    [Theory]
    [InlineData(0)] [InlineData(15)] [InlineData(16)] [InlineData(17)]
    public void Invalid_lengths_and_nil_are_rejected(int length)
    {
        var bytes = ByteString.CopyFrom(new byte[length]);
        Assert.False(EngineGuid.TryFromBytes(bytes, out _));
        Assert.Throws<ArgumentException>(() => EngineGuid.FromBytes(bytes));
        Assert.Throws<ArgumentException>(() => EngineGuid.ToBytes(Guid.Empty));
    }
}
