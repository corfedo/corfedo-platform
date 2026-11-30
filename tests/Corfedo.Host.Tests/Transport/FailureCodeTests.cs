using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Grpc.Core;
using MessagePack;

namespace Corfedo.Host.Tests.Transport;

[Trait("Category", "Unit")]
public sealed class FailureCodeTests
{
    // The fallback of every mapping is Internal, so a member added without its own mapping collides with Internal. A deleted conversation is
    // shown as not found outside the platform.
    [Fact]
    public void Every_member_has_a_distinct_public_name_an_http_status_and_a_grpc_status()
    {
        var members = Enum.GetValues<FailureCode>().Where(x => x != FailureCode.ConversationDeleted).ToArray();
        Assert.Equal(members.Length, members.Select(x => x.PublicName()).Distinct().Count());
        Assert.Equal(("not_found", 404, StatusCode.NotFound), (FailureCode.ConversationDeleted.PublicName(), FailureCode.ConversationDeleted.HttpStatus(),
            OperationFailures.Status(FailureCode.ConversationDeleted)));
        foreach (var code in members.Where(x => x != FailureCode.Internal))
        {
            Assert.NotEqual(500, code.HttpStatus());
            Assert.NotEqual(StatusCode.Internal, OperationFailures.Status(code));
        }
        Assert.Equal((500, StatusCode.Internal), (FailureCode.Internal.HttpStatus(), OperationFailures.Status(FailureCode.Internal)));
    }

    [Fact]
    public void Trailer_round_trips_every_member()
    {
        foreach (var code in Enum.GetValues<FailureCode>())
            Assert.Equal(code, OperationFailures.ToApplication(OperationFailures.ToTransport(new(code, "message"))).Code);
    }

    // A code from a newer release is rebuilt from the gRPC status in the trailer, keeping the destination's message.
    [Fact]
    public void Unknown_code_is_rebuilt_from_its_status()
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(4);
        writer.Write("FutureCode");
        writer.Write("The thing is gone.");
        writer.WriteArrayHeader(0);
        writer.Write((int)StatusCode.NotFound);
        writer.Flush();
        var failure = OperationFailures.ToApplication(new RpcException(new Status(StatusCode.NotFound, "The thing is gone."),
            new Metadata { { OperationFailures.Trailer, buffer.WrittenSpan.ToArray() } }));
        Assert.Equal((FailureCode.NotFound, "The thing is gone."), (failure.Code, failure.Message));
    }
}
