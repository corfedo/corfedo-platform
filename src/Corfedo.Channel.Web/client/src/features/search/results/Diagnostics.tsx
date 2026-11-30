import { Fragment } from 'react';
import { ChevronRightIcon } from 'lucide-react';
import type { SearchAttempt, SearchDiagnostics } from '../model';
import { Badge } from '@/components/ui/badge';
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from '@/components/ui/collapsible';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';

/** A duration in microseconds: "<1 ms" below a millisecond, one decimal below 10 ms, whole milliseconds, then seconds. */
export function duration(us: number | undefined) {
  if (us === undefined) return '—';
  if (us < 1000) return '<1 ms';
  if (us < 10_000) return `${(us / 1000).toFixed(1)} ms`;
  if (us < 1_000_000) return `${Math.round(us / 1000)} ms`;
  return `${(us / 1_000_000).toFixed(2)} s`;
}

const attemptUs = (attempt: SearchAttempt) => attempt.gatewayQueueUs + attempt.leaseUs + attempt.callUs;
// Time on the wire and in the engine's transport: the call less what the engine reports for queueing and computing.
const transportUs = (attempt: SearchAttempt) =>
  attempt.engineQueueUs === undefined || attempt.engineComputeUs === undefined
    ? undefined
    : Math.max(0, attempt.callUs - attempt.engineQueueUs - attempt.engineComputeUs);

// The parts of an attempt in the order they happen. Without engine timings (a failed call) the call stays one part.
const parts = {
  gateway: { label: 'Gateway queue', className: 'bg-warning/45' },
  lease: { label: 'Connection lease', className: 'bg-info' },
  queue: { label: 'Engine queue', className: 'bg-warning' },
  compute: { label: 'Engine compute', className: 'bg-primary' },
  transport: { label: 'Transport', className: 'bg-muted-foreground/55' },
  call: { label: 'Call without engine timings', className: 'bg-muted-foreground/25' },
};
type Part = keyof typeof parts;
function segments(attempt: SearchAttempt): { part: Part; us: number }[] {
  const transport = transportUs(attempt);
  return [
    { part: 'gateway', us: attempt.gatewayQueueUs },
    { part: 'lease', us: attempt.leaseUs },
    ...(transport === undefined
      ? [{ part: 'call' as const, us: attempt.callUs }]
      : [
          { part: 'queue' as const, us: attempt.engineQueueUs! },
          { part: 'compute' as const, us: attempt.engineComputeUs! },
          { part: 'transport' as const, us: transport },
        ]),
  ];
}
const segmentsUs = (attempt: SearchAttempt) => segments(attempt).reduce((sum, segment) => sum + segment.us, 0);

/**
 * The query time in Search details. With diagnostics it opens to the server phases, the network and browser overhead and every
 * engine attempt per execution group, slowest group first.
 */
export function QueryTime({
  elapsedMs,
  diagnostics,
  label,
  defaultOpen,
}: {
  elapsedMs: number;
  diagnostics?: SearchDiagnostics;
  label: string;
  defaultOpen?: boolean;
}) {
  if (!diagnostics) return <span className="tabular">{label}</span>;
  return (
    <Collapsible defaultOpen={defaultOpen}>
      <QueryTimeTrigger label={label} />
      <QueryTimeDetails elapsedMs={elapsedMs} diagnostics={diagnostics} />
    </Collapsible>
  );
}

/** The query time that opens its details; the details may sit elsewhere inside the same `Collapsible`. */
export function QueryTimeTrigger({ label }: { label: string }) {
  return (
    <CollapsibleTrigger className="group inline-flex items-center gap-1 rounded-sm tabular hover:text-foreground">
      {label}
      <ChevronRightIcon
        className="size-3.5 transition-transform duration-150 group-data-[state=open]:rotate-90 motion-reduce:transition-none"
        aria-hidden="true"
      />
      <span className="sr-only">Show timing details</span>
    </CollapsibleTrigger>
  );
}

/**
 * The timings: phases, then one row per engine attempt with its total and a bar split into its parts, all bars on one scale so
 * the slow node stands out. The bar's label and tooltip carry the exact values.
 */
export function QueryTimeDetails({ elapsedMs, diagnostics }: { elapsedMs: number; diagnostics: SearchDiagnostics }) {
  const { phases } = diagnostics;
  const attempts = diagnostics.groups.flatMap((group) => group.attempts);
  const scale = Math.max(1, ...attempts.map(segmentsUs));
  const shown = new Set(
    attempts.flatMap((attempt) =>
      segments(attempt)
        .filter((segment) => segment.us > 0)
        .map((segment) => segment.part),
    ),
  );
  return (
    <CollapsibleContent className="mt-2 grid gap-3">
      <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-0.5 tabular">
        <dt className="text-muted-foreground">Prepare</dt>
        <dd>{duration(phases.prepareUs)}</dd>
        <dt className="text-muted-foreground">Engine calls</dt>
        <dd>{duration(phases.executeUs)}</dd>
        <dt className="text-muted-foreground">Complete</dt>
        <dd>{duration(phases.completeUs)}</dd>
        <dt className="text-muted-foreground">Server total</dt>
        <dd>{duration(phases.totalUs)}</dd>
        <dt className="text-muted-foreground">Network and browser</dt>
        <dd>{duration(Math.max(0, elapsedMs * 1000 - phases.totalUs))}</dd>
      </dl>
      <Groups diagnostics={diagnostics} scale={scale} />
      {shown.size > 0 && (
        <ul aria-label="Legend" className="flex flex-wrap gap-x-3 gap-y-1 text-muted-foreground">
          {(Object.keys(parts) as Part[])
            .filter((part) => shown.has(part))
            .map((part) => (
              <li key={part} className="inline-flex items-center gap-1.5">
                <span aria-hidden="true" className={`size-2 rounded-[2px] ${parts[part].className}`} />
                {parts[part].label}
              </li>
            ))}
        </ul>
      )}
    </CollapsibleContent>
  );
}

function Groups({ diagnostics, scale }: { diagnostics: SearchDiagnostics; scale: number }) {
  const groups = [...diagnostics.groups].sort(
    (a, b) => Math.max(0, ...b.attempts.map(attemptUs)) - Math.max(0, ...a.attempts.map(attemptUs)),
  );
  if (!groups.length) return null;
  return (
    <div className="grid gap-2">
      {groups.map((group) => (
        <section key={group.index} className="grid gap-1">
          <h3 className="font-medium">
            Group {group.index + 1}
            <span className="font-normal text-muted-foreground">
              {' '}
              · {group.repositories} {group.repositories === 1 ? 'repository' : 'repositories'}
            </span>
          </h3>
          {group.attempts.length === 0 ? (
            <p className="text-muted-foreground">Not run</p>
          ) : (
            <div className="grid grid-cols-[minmax(0,8rem)_auto_minmax(0,1fr)] items-center gap-x-2 gap-y-1">
              {group.attempts.map((attempt, index) => (
                <Attempt key={index} attempt={attempt} scale={scale} />
              ))}
            </div>
          )}
        </section>
      ))}
    </div>
  );
}

function Attempt({ attempt, scale }: { attempt: SearchAttempt; scale: number }) {
  const pieces = segments(attempt);
  const description = pieces.map((segment) => `${parts[segment.part].label} ${duration(segment.us)}`).join(', ');
  return (
    <>
      <span className="truncate font-mono" title={attempt.nodeId}>
        {attempt.nodeId ?? '—'}
      </span>
      <span className="text-right tabular">{duration(attemptUs(attempt))}</span>
      <span className="flex min-w-0 items-center gap-2">
        {attempt.outcome !== 'Ok' && <Badge variant="danger">{attempt.outcome}</Badge>}
        <Tooltip>
          <TooltipTrigger asChild>
            <span tabIndex={0} role="img" aria-label={description} className="flex h-3 min-w-0 flex-1 items-center rounded-sm">
              <span
                style={{ width: `${(segmentsUs(attempt) / scale) * 100}%` }}
                className="flex h-2.5 min-w-0.5 gap-px overflow-hidden rounded-[2px]"
              >
                {pieces
                  .filter((segment) => segment.us > 0)
                  .map((segment) => (
                    <span key={segment.part} style={{ flexGrow: segment.us }} className={`basis-0 ${parts[segment.part].className}`} />
                  ))}
              </span>
            </span>
          </TooltipTrigger>
          <TooltipContent side="bottom">
            <dl className="grid grid-cols-[auto_auto] gap-x-3 tabular">
              {pieces.map((segment) => (
                <Fragment key={segment.part}>
                  <dt>{parts[segment.part].label}</dt>
                  <dd className="text-right">{duration(segment.us)}</dd>
                </Fragment>
              ))}
            </dl>
          </TooltipContent>
        </Tooltip>
      </span>
    </>
  );
}
