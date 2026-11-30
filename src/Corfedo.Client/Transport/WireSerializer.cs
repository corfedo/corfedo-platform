using System.Text;
using Corfedo.Contracts.Execution;
using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;

namespace Corfedo.Client.Transport;

/// <summary>
/// MessagePack options of every internal call. Payloads are untrusted on both sides: parsing is bounded in object graph depth. Strings
/// are strict UTF-8 in both directions.
/// </summary>
public static class WireSerializer
{
    public const int MaximumObjectGraphDepth = 64;

    public static MessagePackSerializerOptions Options { get; } = MessagePackSerializerOptions.Standard
        .WithResolver(CompositeResolver.Create([StrictStringFormatter.Instance], [ContractResolver.Instance, StandardResolver.Instance]))
        .WithSecurity(MessagePackSecurity.UntrustedData.WithMaximumObjectGraphDepth(MaximumObjectGraphDepth));
}

/// <summary>
/// Rejects ill-formed UTF-16 when writing and invalid UTF-8 when reading. The default formatter substitutes U+FFFD, so a remote
/// destination would receive a different, possibly valid, value than a local one.
/// </summary>
internal sealed class StrictStringFormatter : IMessagePackFormatter<string?>
{
    public static readonly StrictStringFormatter Instance = new();
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public void Serialize(ref MessagePackWriter writer, string? value, MessagePackSerializerOptions options)
    {
        if (value is not null && value.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF') >= 0)
        {
            try
            {
                Strict.GetByteCount(value);
            }
            catch (EncoderFallbackException)
            {
                throw new MessagePackSerializationException("A string is not well-formed UTF-16.");
            }
        }

        writer.Write(value);
    }

    public string? Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
    {
        if (reader.ReadStringSequence() is not { } bytes) return null;
        try
        {
            return Strict.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new MessagePackSerializationException("A string is not valid UTF-8.");
        }
    }
}
