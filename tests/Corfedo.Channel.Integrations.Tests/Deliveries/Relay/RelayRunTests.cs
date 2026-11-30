using Corfedo.Channel.Integrations.Deliveries.Relay;
using Corfedo.Contracts.Ai;

namespace Corfedo.Channel.Integrations.Tests.Deliveries.Relay;

/// <summary>A run as a relay follows its watch.</summary>
public sealed class RelayRunTests
{
    [Fact]
    public void After_a_snapshot_interim_text_holds_only_the_steps_that_ended_in_tool_calls()
    {
        var run = new RelayRun();
        run.Apply(new()
        {
            Kind = WatchAgentRunItemKind.Snapshot,
            Snapshot = new()
            {
                ThroughSequence = 9, Status = AiRunStatus.Running, RootAgentInstanceId = Guid.NewGuid(), CompletedStepNumber = 2,
                Tools =
                [
                    new()
                    {
                        ToolInvocationId = Guid.NewGuid(), Name = "search_code", Kind = AiRunToolKind.Core, State = AiRunToolState.Completed,
                        StartedAt = DateTimeOffset.UnixEpoch, Subagent = false, StepNumber = 1
                    }
                ]
            }
        });
        run.Apply(new() { Kind = WatchAgentRunItemKind.SnapshotText, Text = new() { StepNumber = 1, Text = "Searching the indexer." } });
        run.Apply(new() { Kind = WatchAgentRunItemKind.SnapshotText, Text = new() { StepNumber = 2, Text = "The index is built in Indexer.cs." } });
        run.Apply(new() { Kind = WatchAgentRunItemKind.SnapshotEnd, ThroughSequence = 9 });

        Assert.Equal("Searching the indexer.", run.InterimText());
    }
}
