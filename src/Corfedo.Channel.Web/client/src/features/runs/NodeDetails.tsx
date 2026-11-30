import { useMemo, useState, type ReactNode } from 'react';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { WrapTextIcon } from 'lucide-react';
import type {
  BrowserAttemptOutcome,
  BrowserTraceAgentComposition,
  BrowserTraceEntry,
  BrowserTraceNode,
  BrowserTraceNodeDetail,
} from '../../api/generated';
import { useSecurityScope } from '../../app/context';
import { preferenceKey, usePreference } from '../../app/preferences';
import { CodeSnippet } from '../../components/corfedo/CodeSnippet';
import { SourcePath } from '../../components/corfedo/Evidence';
import { PreviewPanel } from '../../components/corfedo/PreviewPanel';
import { formatDateTime } from '../../lib/time';
import { toolLabel } from '../ai/tools';
import { firstLines } from '../conversations/model';
import { Field, QueryState } from '../security/parts';
import { JsonView } from './JsonView';
import { parseJsonContainer } from './jsonTable';
import { count, exactCost, formatDuration, hasLevel, operation, spanMs } from './model';
import { nodeIcon, StatusBadge } from './parts';
import { nodeQuery } from './queries';
import type { RunList } from './url';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';

const attemptOutcomes: Record<BrowserAttemptOutcome, string> = {
  completed: 'Finished',
  awaiting: 'Paused to wait for results',
  failed: 'Failed',
  cancelled: 'Cancelled',
  interrupted: 'Interrupted',
};

const entryLabels: Record<BrowserTraceEntry['kind'], string> = {
  user_input: 'Input',
  assistant_text: 'Model output',
  tool_call: 'Tool call',
  tool_result: 'Tool result',
  runtime_note: 'Runtime note',
  segment_started: 'New segment',
};
const collapsedLines = 20;

const compositions: Record<BrowserTraceAgentComposition['composition'], string> = {
  main: 'Same instructions as the main agent.',
  subagent: 'Subagent instructions.',
  last_level_subagent: 'Subagent instructions. This subagent cannot hand work to further subagents.',
};

/**
 * A trace row's details in the preview panel: its structure from the trace, and its
 * content from the node read `detailId` (the run node for the root agent, which adds the run's inputs), each at the levels the viewer has.
 * A `delegate` row standing for its subagent shows the subagent's model, task and answer. The node is read in the trace's list scope.
 */
export function NodeDetails({
  list,
  runId,
  node,
  detailId,
  subagent,
  traceContent,
  now,
  onClose,
}: {
  list: RunList;
  runId: string;
  node: BrowserTraceNode;
  detailId: string;
  subagent?: BrowserTraceNode;
  traceContent: boolean;
  now: number;
  onClose: () => void;
}) {
  const scope = useSecurityScope();
  const detail = useQuery({ ...nodeQuery(scope, list, runId, detailId, node.status), placeholderData: keepPreviousData });
  const { title, detail: provenance } = operation(node, subagent);
  const Icon = nodeIcon(node, subagent);
  return (
    <PreviewPanel
      icon={<Icon />}
      title={node.kind === 'tool' && !subagent ? `Tool call · ${title}` : title}
      provenance={provenance}
      onClose={onClose}
    >
      {/* One column as wide as the panel: frames and long paths inside never widen it. */}
      <div className="grid grid-cols-[minmax(0,1fr)] gap-6 px-4 py-3 text-sm">
        <Structure node={node} subagent={subagent} now={now} />
        {detail.data ? (
          <Content node={node} detail={detail.data} subagent={!!subagent} traceContent={traceContent} />
        ) : (
          <QueryState query={detail} loading="Loading details…" />
        )}
      </div>
    </PreviewPanel>
  );
}

function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section className="grid gap-2">
      <h3 className="font-medium">{title}</h3>
      {children}
    </section>
  );
}

function Structure({ node, subagent, now }: { node: BrowserTraceNode; subagent?: BrowserTraceNode; now: number }) {
  const tokens = [
    ['Input', node.inputTokens],
    ['Output', node.outputTokens],
    ['Cached read', node.cacheReadTokens],
    ['Cached write', node.cacheWriteTokens],
    ['Reasoning', node.reasoningTokens],
  ] as const;
  const reported = tokens.filter(([, value]) => value != null);
  return (
    <>
      <Section title="Overview">
        <dl>
          <Field label="Status">
            <StatusBadge status={node.status} />
          </Field>
          <Field label="Started">{formatDateTime(node.startedAt)}</Field>
          {node.endedAt && <Field label="Ended">{formatDateTime(node.endedAt)}</Field>}
          <Field label={node.endedAt ? 'Duration' : 'Elapsed'}>
            <span className="tabular">{formatDuration(spanMs(node.startedAt, node.endedAt, now))}</span>
          </Field>
          {(subagent?.name ?? (node.kind !== 'tool' && node.name)) && (
            <Field label="Model">
              <span className="font-mono text-code">{subagent?.name ?? node.name}</span>
            </Field>
          )}
          {node.callKind && (
            <Field label="Call kind">{node.callKind === 'normal' ? 'Normal' : node.callKind === 'final' ? 'Final' : 'Repair'}</Field>
          )}
          {node.kind === 'model_call' && node.status !== 'running' && reported.length === 0 && <Field label="Tokens">Not reported</Field>}
          {reported.map(([label, value]) => (
            <Field key={label} label={`${label} tokens`}>
              <span className="tabular">{count(value)!.toLocaleString('en-US')}</span>
            </Field>
          ))}
          {node.kind === 'tool' && !subagent && node.name && (
            <Field label="Tool">
              <span className="font-mono text-code">{node.name}</span>
            </Field>
          )}
          {node.toolKind && (
            <Field label="Tool kind">
              {node.toolKind === 'core' ? 'Corfedo tool' : node.toolKind === 'delegate' ? 'Subagent' : 'Caller’s application'}
            </Field>
          )}
          {node.resultCount != null && (
            <Field label="Results">
              <span className="tabular">{count(node.resultCount)}</span>
            </Field>
          )}
          {count(node.evidenceCount) ? (
            <Field label="Sources">
              <span className="tabular">{count(node.evidenceCount)}</span>
            </Field>
          ) : null}
          {node.errorCode && (
            <Field label="Error">
              <span className="font-mono text-code">{node.errorCode}</span>
            </Field>
          )}
          {node.attemptOutcome && <Field label="Outcome">{attemptOutcomes[node.attemptOutcome]}</Field>}
          {node.failureCategory && (
            <Field label="Failure">
              <span className="font-mono text-code">{node.failureCategory}</span>
            </Field>
          )}
        </dl>
      </Section>
      {(node.cost != null || node.totalCost != null) && (
        <Section title="Cost">
          <dl>
            {node.cost != null && (
              <Field label={node.status === 'running' ? 'Estimate' : 'Cost'}>
                <span className="tabular">{exactCost(node.cost)}</span>
              </Field>
            )}
            {node.costSource && (
              <Field label="Source">{node.costSource === 'reported' ? 'Reported by the provider' : 'Priced from usage'}</Field>
            )}
            {node.costEstimate != null && node.status !== 'running' && (
              <Field label="Estimate at start">
                <span className="tabular">{exactCost(node.costEstimate)}</span>
              </Field>
            )}
            {node.totalCost != null && (
              <Field label="Total">
                <span className="tabular">{exactCost(node.totalCost)}</span>
              </Field>
            )}
          </dl>
        </Section>
      )}
    </>
  );
}

function Content({
  node,
  detail,
  subagent,
  traceContent,
}: {
  node: BrowserTraceNode;
  detail: BrowserTraceNodeDetail;
  subagent: boolean;
  traceContent: boolean;
}) {
  const content = hasLevel(detail.levels, 'content');
  const inputs = detail.inputs;
  // Content withdrawn since the trace loaded is stated once, here.
  const withdrawn = traceContent && !content && <p className="text-muted-foreground">Content is not shown in this workspace.</p>;
  const entries = detail.entries ?? [];
  const sources = (detail.evidence ?? []).filter((item) => item.path);
  return (
    <>
      {withdrawn}
      {content &&
        entries.length > 0 &&
        (node.kind === 'run' || node.kind === 'agent' ? (
          <Section title="Starting context">
            {pairCalls(entries).map((item, index) =>
              item.kind === 'call' ? <ToolCall key={index} {...item} /> : <Entry key={index} entry={item.entry} />,
            )}
          </Section>
        ) : (
          <Section title={subagent ? 'Delegated task' : 'Content'}>
            {pairCalls(entries).map((item, index) =>
              item.kind === 'call' ? <ToolCall key={index} {...item} answer={subagent} /> : <Entry key={index} entry={item.entry} />,
            )}
          </Section>
        ))}
      {content && entries.length === 0 && node.kind === 'model_call' && node.status !== 'running' && (
        <p className="text-muted-foreground">This call wrote nothing that was kept.</p>
      )}
      {detail.waitResult != null && (
        <Section title="Result">
          <Text text={detail.waitResult} title="Result" prose />
        </Section>
      )}
      {sources.length > 0 && (
        <Section title="Sources">
          <ul className="grid grid-cols-[minmax(0,1fr)] gap-1">
            {sources.map((item) => (
              <li key={item.key}>
                <SourcePath
                  repository={item.repositoryName ?? 'Repository without access'}
                  path={item.path!}
                  lines={firstLines(item.occurrences[0]?.lines ?? [])}
                />
              </li>
            ))}
          </ul>
        </Section>
      )}
      {inputs && (
        <>
          {inputs.outputSchema && (
            <Section title="Output format">
              <Text text={inputs.outputSchema} title="Output schema" />
            </Section>
          )}
          {inputs.clientTools && inputs.clientTools.length > 0 && (
            <Section title="Caller’s tools">
              {inputs.clientTools.map((tool) => (
                <div key={tool.name} className="grid gap-1">
                  <p>
                    <span className="font-mono text-code">{tool.name}</span>{' '}
                    <span className="text-muted-foreground">{tool.description}</span>
                  </p>
                  <Text text={tool.parametersSchema} title="Parameters" />
                </div>
              ))}
            </Section>
          )}
          <Section title="Instructions">
            <dl>
              <Field label="Included">{inputs.includedSections.join(', ') || 'None'}</Field>
              {inputs.omittedSections.length > 0 && (
                <Field label="Left out">{inputs.omittedSections.map((item) => `${item.id} (${item.reason})`).join(', ')}</Field>
              )}
            </dl>
            {inputs.systemPrompt && (
              <Text
                text={inputs.systemPrompt.replace('[output schema]', 'Output format shown under Content')}
                title="System prompt"
                prose
              />
            )}
          </Section>
        </>
      )}
      {detail.agent && <AgentInstructions agent={detail.agent} />}
    </>
  );
}

/** The instructions a subagent or a fork ran with and their sections; with System prompt, the instructions themselves. */
export function AgentInstructions({ agent }: { agent: BrowserTraceAgentComposition }) {
  return (
    <Section title="Instructions">
      <p className="text-muted-foreground">{compositions[agent.composition]}</p>
      <dl>
        <Field label="Included">{agent.includedSections.join(', ') || 'None'}</Field>
        {agent.omittedSections.length > 0 && (
          <Field label="Left out">{agent.omittedSections.map((item) => `${item.id} (${item.reason})`).join(', ')}</Field>
        )}
      </dl>
      {agent.systemPrompt && (
        <Text text={agent.systemPrompt.replace('[output schema]', 'Output format shown on the main agent')} title="System prompt" prose />
      )}
    </Section>
  );
}

type Item = { kind: 'entry'; entry: BrowserTraceEntry } | { kind: 'call'; call?: BrowserTraceEntry; result?: BrowserTraceEntry };

/** Entries in order with each tool call joined by its result, matched by tool invocation, at the call's place. */
function pairCalls(entries: readonly BrowserTraceEntry[]): Item[] {
  const items: Item[] = [];
  const calls = new Map<string, Extract<Item, { kind: 'call' }>>();
  for (const entry of entries) {
    const id = (entry.kind === 'tool_call' || entry.kind === 'tool_result') && entry.toolInvocationId;
    if (!id) {
      items.push({ kind: 'entry', entry });
      continue;
    }
    let item = calls.get(id);
    if (!item) {
      item = { kind: 'call' };
      calls.set(id, item);
      items.push(item);
    }
    if (entry.kind === 'tool_call') item.call = entry;
    else item.result = entry;
  }
  return items;
}

/** One tool call with its arguments and its result, marked when it is an error. A delegation's result is the subagent's answer. */
function ToolCall({ call, result, answer }: { call?: BrowserTraceEntry; result?: BrowserTraceEntry; answer?: boolean }) {
  const name = call?.toolName ?? undefined;
  const error = !!result?.isError;
  return (
    <div className={cn('grid gap-2 rounded-lg border p-3', error && 'border-danger/50')}>
      <p>
        {name ? toolLabel(name) : 'Tool call'}
        {name && toolLabel(name) !== name && <span className="ml-2 font-mono text-code text-muted-foreground">{name}</span>}
      </p>
      {call?.text != null && <Text text={call.text} title="Arguments" />}
      {!result ? (
        <p className="text-xs text-muted-foreground">No result yet</p>
      ) : result.text == null ? (
        <p className={cn('text-xs', error ? 'text-danger' : 'text-muted-foreground')}>{error ? 'Error' : 'Result'}</p>
      ) : (
        <Text text={result.text} title={error ? 'Error' : answer ? 'Answer' : 'Result'} prose={error || answer} />
      )}
    </div>
  );
}

/** An entry in order. */
function Entry({ entry }: { entry: BrowserTraceEntry }) {
  const label = entryLabels[entry.kind];
  if (entry.text == null) return <p className="text-xs text-muted-foreground">{label}</p>;
  return <Text text={entry.text} title={label} prose />;
}

/** Whether long lines of tool results and other code-like text wrap; a local preference, unwrapped by default. */
const wrapKey = preferenceKey('trace-wrap-lines');

/**
 * Stored text in a frame titled `title`: a JSON object or array as a table with a raw view, other text as stored in a code frame, where
 * more than 20 lines collapse behind Show all; Copy copies all of it. `prose` (what a person or a model wrote) always wraps; other text keeps its lines, which a
 * Wrap toggle in the frame header wraps for every frame.
 */
export function Text({ text, title, prose = false }: { text: string; title: string; prose?: boolean }) {
  const [all, setAll] = useState(false);
  const [wrapLines, setWrapLines] = usePreference(wrapKey);
  const json = useMemo(() => parseJsonContainer(text), [text]);
  if (json !== undefined) return <JsonView value={json} title={title} />;
  const lines = text.split('\n');
  const long = lines.length > collapsedLines;
  const shown = long && !all ? lines.slice(0, collapsedLines).join('\n') : text;
  const more = long && (
    <Button variant="link" size="sm" className="h-auto w-fit p-0" onClick={() => setAll(!all)}>
      {all ? 'Show less' : `Show all ${lines.length} lines`}
    </Button>
  );
  const wrapped = wrapLines === 'true';
  const toggle = !prose && (
    <Button
      variant="ghost"
      size="sm"
      className="text-muted-foreground"
      aria-pressed={wrapped}
      onClick={() => setWrapLines(wrapped ? null : 'true')}
    >
      <WrapTextIcon aria-hidden="true" />
      Wrap
    </Button>
  );
  return (
    <div className="grid gap-1">
      <CodeSnippet code={shown} copyText={text} title={title} wrap={prose || wrapped} actions={toggle || undefined} />
      {more}
    </div>
  );
}
