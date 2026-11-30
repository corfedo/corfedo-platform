using Corfedo.Contracts.Execution;
using Grpc.Core;
using MessagePack;

namespace Corfedo.Client.Transport;

/// <summary>The request message of an operation method: the MessagePack array <c>[authority, payload]</c>.</summary>
public sealed class RemoteCall<TRequest>(InvocationAuthority authority, TRequest payload) where TRequest : class
{
    public InvocationAuthority Authority { get; } = authority;
    public TRequest Payload { get; } = payload;
}

/// <summary>MessagePack marshallers that write into and read from gRPC's own buffers.</summary>
public static class WireMarshallers
{
    public static Marshaller<RemoteCall<TRequest>> Call<TRequest>() where TRequest : class => Marshallers.Create<RemoteCall<TRequest>>(
        (call, context) =>
        {
            var writer = new MessagePackWriter(context.GetBufferWriter());
            writer.WriteArrayHeader(2);
            try
            {
                MessagePackSerializer.Serialize(ref writer, call.Authority, WireSerializer.Options);
                MessagePackSerializer.Serialize(ref writer, call.Payload, WireSerializer.Options);
            }
            catch (MessagePackSerializationException)
            {
                throw Malformed();
            }

            writer.Flush();
            context.Complete();
        },
        context =>
        {
            try
            {
                var reader = new MessagePackReader(context.PayloadAsReadOnlySequence());
                if (reader.ReadArrayHeader() != 2) throw Malformed();
                var authority = MessagePackSerializer.Deserialize<InvocationAuthority>(ref reader, WireSerializer.Options);
                var payload = MessagePackSerializer.Deserialize<TRequest>(ref reader, WireSerializer.Options);
                if (!reader.End) throw Malformed();
                return new(authority, payload);
            }
            catch (Exception error) when (error is MessagePackSerializationException or EndOfStreamException)
            {
                throw Malformed();
            }
        });

    public static Marshaller<T> Message<T>() where T : class => Marshallers.Create<T>(
        (value, context) =>
        {
            var writer = new MessagePackWriter(context.GetBufferWriter());
            MessagePackSerializer.Serialize(ref writer, value, WireSerializer.Options);
            writer.Flush();
            context.Complete();
        },
        context =>
        {
            try
            {
                var reader = new MessagePackReader(context.PayloadAsReadOnlySequence());
                var value = MessagePackSerializer.Deserialize<T>(ref reader, WireSerializer.Options);
                return reader.End ? value : throw Malformed();
            }
            catch (Exception error) when (error is MessagePackSerializationException or EndOfStreamException)
            {
                throw Malformed();
            }
        });

    private static RpcException Malformed() => OperationFailures.ToTransport(new(FailureCode.InvalidArgument, "The operation payload is malformed."));
}
