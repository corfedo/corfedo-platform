import type { ReactNode } from 'react';
import { ChevronRightIcon } from 'lucide-react';
import { formatCost, formatDuration, formatTokens } from './model';
import type { Finding, FindingSeverity, TimeShare, TimeSplit, TraceTotals } from './insights';
import { Badge } from '@/components/ui/badge';
import { cn } from '@/lib/utils';

/** Fills of the time split; the trace's bars use the same colour for each kind. */
export const shareFills: Record<TimeShare, string> = {
  model: 'bg-[color-mix(in_oklab,var(--accent-end)_70%,transparent)]',
  tools: 'bg-muted-foreground/45',
  subagents: 'bg-primary/60',
  waiting: 'bg-[repeating-linear-gradient(135deg,var(--info)_0_3px,transparent_3px_6px)]',
  other: 'bg-muted-foreground/15',
};
const shareLabels: Record<TimeShare, string> = {
  model: 'Model',
  tools: 'Tools',
  subagents: 'Subagents',
  waiting: 'Waiting',
  other: 'Other',
};

function Figure({ label, value, detail, tone }: { label: string; value: ReactNode; detail: ReactNode; tone?: 'warning' }) {
  return (
    <div className="grid min-w-0 content-start">
      <span className="text-xs text-muted-foreground">{label}</span>
      <span className="text-xl font-semibold whitespace-nowrap tabular">{value}</span>
      <span className={cn('truncate text-xs tabular', tone === 'warning' ? 'text-warning' : 'text-muted-foreground')}>{detail}</span>
    </div>
  );
}

/**
 * The run in figures: duration, tool calls, tokens and, with Costs, cost; beside them the run's time split by what the root agent was
 * doing. "Other" is recovery between attempts and overhead.
 */
export function TraceSummary({
  duration,
  totals,
  split,
  cost,
  costCap,
}: {
  duration: number;
  totals: TraceTotals;
  split: TimeSplit;
  cost?: number | string | null;
  costCap?: number | string | null;
}) {
  const shares = (Object.keys(shareLabels) as TimeShare[]).filter((share) => split[share] > 0);
  const total = Math.max(
    1,
    shares.reduce((sum, share) => sum + split[share], 0),
  );
  const toolNote = [totals.emptyToolCalls && `${totals.emptyToolCalls} empty`, totals.failedToolCalls && `${totals.failedToolCalls} failed`]
    .filter(Boolean)
    .join(' · ');
  const calls = `${totals.modelCalls} model ${totals.modelCalls === 1 ? 'call' : 'calls'}`;
  return (
    <section aria-label="Summary" className="mb-4 rounded-lg border bg-card px-4 py-3.5 @container">
      <div className="grid gap-x-8 gap-y-4 @5xl:grid-cols-2 @5xl:items-end">
        <div className="grid grid-cols-2 gap-x-6 gap-y-3 @xl:grid-cols-4">
          <Figure
            label="Duration"
            value={formatDuration(duration)}
            detail={totals.subagents ? `${calls} · ${totals.subagents} ${totals.subagents === 1 ? 'subagent' : 'subagents'}` : calls}
          />
          <Figure
            label="Tool calls"
            value={totals.toolCalls}
            detail={toolNote || (totals.toolCalls ? 'All returned results' : 'None')}
            tone={toolNote ? 'warning' : undefined}
          />
          <Figure
            label="Tokens in / out"
            value={
              <>
                {formatTokens(totals.inputTokens) ?? '—'}{' '}
                <span className="font-normal text-muted-foreground">/ {formatTokens(totals.outputTokens) ?? '—'}</span>
              </>
            }
            detail={
              totals.inputTokens
                ? totals.cachedTokens
                  ? `${Math.round((totals.cachedTokens / totals.inputTokens) * 100)} % cached`
                  : 'None cached'
                : 'Not reported'
            }
          />
          {cost !== undefined && (
            <Figure
              label="Cost"
              value={formatCost(cost) ?? '—'}
              detail={costCap != null ? `of ${formatCost(costCap)} cap` : 'No cost cap'}
            />
          )}
        </div>
        <div className="grid gap-2">
          <div
            className="flex h-2.5 gap-0.5 overflow-hidden rounded-full"
            role="img"
            aria-label={shares.map((share) => `${shareLabels[share]} ${formatDuration(split[share])}`).join(', ')}
          >
            {shares.map((share) => (
              <span
                key={share}
                className={shareFills[share]}
                style={{ flexGrow: split[share] }}
                title={`${shareLabels[share]} ${formatDuration(split[share])}`}
              />
            ))}
          </div>
          <ul className="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
            {shares.map((share) => (
              <li key={share} className="flex items-center gap-1.5">
                <span aria-hidden="true" className={cn('size-2.5 rounded-sm', shareFills[share])} />
                {shareLabels[share]}
                <span className="font-medium text-foreground tabular">{formatDuration(split[share])}</span>
                <span className="tabular">· {Math.round((split[share] / total) * 100)} %</span>
              </li>
            ))}
          </ul>
        </div>
      </div>
    </section>
  );
}

export const severityLabels: Record<FindingSeverity, string> = { error: 'Error', warning: 'Warning', insight: 'Insight' };
const severityVariants = { error: 'danger', warning: 'warning', insight: 'default' } as const;

/** "1 error · 2 warnings · 3 insights" */
export const severityCounts = (list: readonly Finding[]) =>
  (['error', 'warning', 'insight'] as const)
    .map((severity) => [severity, list.filter((finding) => finding.severity === severity).length] as const)
    .filter(([, total]) => total > 0)
    .map(([severity, total]) => `${total} ${severityLabels[severity].toLowerCase()}${total > 1 ? 's' : ''}`)
    .join(' · ');

/**
 * The run's findings as a collapsible section: one row per finding with its severity, title, explanation, category and impact. Selecting
 * a row shows its rows in the trace; selecting it again clears them.
 */
export function TraceFindings({
  findings,
  open,
  onOpenChange,
  selected,
  onSelect,
}: {
  findings: readonly Finding[];
  open: boolean;
  onOpenChange: (open: boolean) => void;
  selected?: string;
  onSelect: (key: string | undefined) => void;
}) {
  return (
    <section aria-label="Findings" className="mb-4 overflow-clip rounded-lg border bg-card">
      <button
        type="button"
        aria-expanded={open}
        onClick={() => onOpenChange(!open)}
        className="flex h-11 w-full items-center gap-2.5 px-4 text-left transition-colors hover:bg-accent focus-visible:-outline-offset-2"
      >
        <ChevronRightIcon
          aria-hidden="true"
          className={cn('size-4 text-muted-foreground transition-transform motion-reduce:transition-none', open && 'rotate-90')}
        />
        <span className="font-semibold">Findings</span>
        <span className="text-muted-foreground">{severityCounts(findings)}</span>
        <span className="ml-auto text-xs text-muted-foreground">{open ? 'Collapse' : 'Expand'}</span>
      </button>
      {open && (
        <ul>
          {findings.map((finding) => {
            const active = finding.key === selected;
            return (
              <li key={finding.key} className="border-t">
                <button
                  type="button"
                  aria-pressed={active}
                  onClick={() => onSelect(active ? undefined : finding.key)}
                  className={cn(
                    'grid w-full items-center gap-x-4 gap-y-0.5 px-4 py-2.5 text-left transition-colors hover:bg-accent focus-visible:-outline-offset-2',
                    'grid-cols-[5.5rem_minmax(0,1fr)_auto] md:min-h-11 md:grid-cols-[5.5rem_minmax(12rem,2fr)_minmax(0,3fr)_7rem_8rem] md:py-0',
                    active && 'bg-selected hover:bg-selected',
                  )}
                >
                  <span>
                    <Badge variant={severityVariants[finding.severity]} className="text-[11px] font-semibold tracking-wide uppercase">
                      {severityLabels[finding.severity]}
                    </Badge>
                  </span>
                  <span className="truncate font-medium">{finding.title}</span>
                  <span className="col-start-2 truncate text-muted-foreground md:col-start-auto" title={finding.text}>
                    {finding.text}
                  </span>
                  <span className="text-muted-foreground max-md:hidden">{finding.category}</span>
                  <span className="row-start-1 text-right whitespace-nowrap tabular max-md:col-start-3 md:row-start-auto">
                    {finding.impact}
                  </span>
                </button>
              </li>
            );
          })}
        </ul>
      )}
    </section>
  );
}
