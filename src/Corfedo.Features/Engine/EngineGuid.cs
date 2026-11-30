using Google.Protobuf;

namespace Corfedo.Features.Engine;

public static class EngineGuid
{
    public static ByteString ToBytes(Guid value)
    {
        if (value == Guid.Empty) throw new ArgumentException("Engine UUIDs must be non-nil.", nameof(value));
        return ByteString.CopyFrom(value.ToByteArray(bigEndian: true));
    }

    public static bool TryFromBytes(ByteString? value, out Guid id)
    {
        id = value is { Length: 16 } ? new Guid(value.Span, bigEndian: true) : Guid.Empty;
        return id != Guid.Empty;
    }

    /// <summary>An optional UUID: null when empty. Registration has validated any other value.</summary>
    public static Guid? FromOptionalBytes(ByteString value) => value.IsEmpty ? null : FromBytes(value);

    public static Guid FromBytes(ByteString value)
    {
        if (value.Length != 16) throw new ArgumentException("Engine UUIDs require 16 bytes.", nameof(value));
        var id = new Guid(value.Span, bigEndian: true);
        if (id == Guid.Empty) throw new ArgumentException("Engine UUIDs must be non-nil.", nameof(value));
        return id;
    }
}
