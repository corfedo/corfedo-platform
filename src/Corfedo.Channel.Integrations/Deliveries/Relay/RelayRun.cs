using System.Text;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Channel.Integrations.Deliveries.Relay;

public enum RelayToolState { InProgress, Complete, Error }

/// <summary>One tool call of a run as a relay shows it, by a stable ID, with a title from the tool's name.</summary>
public sealed record RelayTool
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required RelayToolState State { get; init; }
}

/// <summary>
/// A run as a relay follows its watch (<see cref="RelayRunWatch"/>): the root agent's text by step, the tool calls of the run, its status and outcome, and the cursor
/// read through, as it streams; the final answer is read from the run's conversation. A snapshot replaces the state. <see cref="Replaced"/> records that text already read may have changed: a reset replaced
/// the state, or a new attempt of the root superseded text of a step in progress. Answer text lives only here, in memory.
/// </summary>
public sealed class RelayRun
{
    private readonly SortedDictionary<int, StringBuilder> _steps = [];
    private readonly Dictionary<Guid, int> _toolIndex = [];
    private readonly List<RelayTool> _tools = [];
    private Guid _root;
    private int _completedStep, _interimStep;

    public bool Ready { get; private set; }
    public long Cursor { get; private set; }
    public AiRunStatus Status { get; private set; }
    public AiRunOutcome? Outcome { get; private set; }
    /// <summary>Why an ended run failed, as AI execution categorized it; null for a run that did not fail or recorded no category.</summary>
    public string? FailureCategory { get; private set; }
    public bool Replaced { get; private set; }
    /// <summary>Grows with every change of the tool calls, so a reader can tell whether its copy is current.</summary>
    public int ToolsVersion { get; private set; }

    public void Apply(WatchAgentRunItem item)
    {
        switch (item.Kind)
        {
            case WatchAgentRunItemKind.Reset:
                Replaced = true;
                break;
            case WatchAgentRunItemKind.Snapshot when item.Snapshot is { } snapshot:
                _steps.Clear();
                _toolIndex.Clear();
                _tools.Clear();
                foreach (var tool in snapshot.Tools)
                    Add(new()
                    {
                        Id = tool.ToolInvocationId.ToString("N"), Title = Title(tool.Name),
                        State = tool.State switch { AiRunToolState.Started => RelayToolState.InProgress, AiRunToolState.Completed => RelayToolState.Complete, _ => RelayToolState.Error }
                    }, tool.ToolInvocationId);
                (_root, _completedStep, Status, Outcome, FailureCategory) = (snapshot.RootAgentInstanceId, snapshot.CompletedStepNumber, snapshot.Status,
                    snapshot.Outcome, snapshot.FailureCategory);
                // A root step with a tool invocation, its own or one of a subagent it started, ended in tool calls. The snapshot of an ended
                // run lists no tool invocations.
                _interimStep = snapshot.Tools.Select(x => x.StepNumber).DefaultIfEmpty().Max();
                ToolsVersion++;
                break;
            case WatchAgentRunItemKind.SnapshotText when item.Text is { } text:
                Step(text.StepNumber).Append(text.Text);
                break;
            case WatchAgentRunItemKind.SnapshotEnd:
                (Cursor, Ready) = (item.ThroughSequence ?? Cursor, true);
                break;
            case WatchAgentRunItemKind.Event when item.Event is { } journal:
                Apply(journal);
                break;
        }
    }

    private void Apply(AgentRunEvent journal)
    {
        Cursor = journal.Sequence;
        if (journal.Kind is not ("text_delta" or "step_completed" or "attempt_started" or "tool_started" or "tool_completed" or "state_changed" or "run_completed"))
            return;
        switch (AgentEventPayloads.Deserialize(journal.Payload))
        {
            case TextDeltaEvent delta:
                Step(delta.StepNumber).Append(delta.Text);
                break;
            case StepCompletedEvent step when step.AgentInstanceId == _root:
                _completedStep = Math.Max(_completedStep, step.StepNumber);
                if (step.Finish == AgentStepFinish.ToolCalls) _interimStep = Math.Max(_interimStep, step.StepNumber);
                break;
            case AttemptStartedEvent attempt when attempt.AgentInstanceId == _root:
                foreach (var superseded in _steps.Keys.Where(x => x > _completedStep).ToArray())
                {
                    Replaced |= _steps[superseded].Length > 0;
                    _steps.Remove(superseded);
                }
                break;
            case ToolStartedEvent started when !_toolIndex.ContainsKey(started.ToolInvocationId):
                Add(new() { Id = started.ToolInvocationId.ToString("N"), Title = Title(started.Name), State = RelayToolState.InProgress }, started.ToolInvocationId);
                ToolsVersion++;
                break;
            case ToolCompletedEvent completed when _toolIndex.TryGetValue(completed.ToolInvocationId, out var index):
                _tools[index] = _tools[index] with { State = completed.ErrorCode is null ? RelayToolState.Complete : RelayToolState.Error };
                ToolsVersion++;
                break;
            case RunStateChangedEvent state:
                (Status, Outcome) = ((AiRunStatus)state.Status, (AiRunOutcome?)state.Outcome ?? Outcome);
                break;
            case RunCompletedEvent end:
                (Status, Outcome, FailureCategory) = (AiRunStatus.Terminal, (AiRunOutcome)end.Outcome, end.FailureCategory);
                break;
        }
    }

    public bool Ended => Status == AiRunStatus.Terminal && Outcome is not null;

    /// <summary>The root's text of every step that wrote any, steps separated by a blank line; it only grows unless <see cref="Replaced"/>.</summary>
    public string Text() => string.Join("\n\n", _steps.Values.Where(x => x.Length > 0).Select(x => x.ToString()));

    /// <summary>
    /// The root's text of the steps up to the last one that ended in tool calls, joined as <see cref="Text"/> joins it: the run continued
    /// after it, so it is not the answer. Text of a later step is not part of it, as it may be the answer.
    /// </summary>
    public string InterimText() =>
        string.Join("\n\n", _steps.Where(x => x.Key <= _interimStep && x.Value.Length > 0).Select(x => x.Value.ToString()));

    public IReadOnlyList<RelayTool> Tools() => [.. _tools];

    private StringBuilder Step(int number)
    {
        if (!_steps.TryGetValue(number, out var text)) _steps[number] = text = new();
        return text;
    }

    private void Add(RelayTool task, Guid id)
    {
        _toolIndex[id] = _tools.Count;
        _tools.Add(task);
    }

    /// <summary>A tool call's title from its tool's name: search_code reads "Search code".</summary>
    public static string Title(string name)
    {
        var words = name.Replace('_', ' ').Replace('.', ' ').Trim();
        return words.Length == 0 ? "Tool call" : char.ToUpperInvariant(words[0]) + words[1..];
    }
}
