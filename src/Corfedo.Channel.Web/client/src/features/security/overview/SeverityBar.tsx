import { useState } from 'react';
import { Link } from '@tanstack/react-router';
import type { BrowserSecurityDirectnessCounts, BrowserSecuritySeverityCount } from '../../../api/generated';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';
import type { Severity } from '../model';
import { severityTotals } from './model';

/** Segment fills by severity, matching the severity badges; the labels in the legend carry the meaning. */
export const severityFill: Record<Severity, string> = {
  Critical: 'bg-danger',
  High: 'bg-[color-mix(in_oklab,var(--danger)_55%,var(--card))]',
  Medium: 'bg-warning',
  Low: 'bg-info',
  None: 'bg-[color-mix(in_oklab,var(--muted-foreground)_45%,var(--card))]',
  Unknown: 'bg-[color-mix(in_oklab,var(--muted-foreground)_25%,var(--card))]',
};

const count = (value: number | string) => Number(value).toLocaleString('en-US');
const share = (part: number, total: number) => (part * 100 < total ? '<1%' : `${Math.round((part * 100) / total)}%`);

/**
 * Open findings as one stacked bar with a labelled legend, each segment and entry linking to the queue filtered by its severity,
 * and the direct, transitive and unknown split as text. The segments and the split each add up to the open findings. Pointing
 * at a segment or entry highlights both; a segment's tooltip adds its share of the open findings. The legend is the keyboard
 * and screen reader path, so the segments are pointer-only.
 */
export function SeverityBar({
  severities,
  directness,
}: {
  severities: BrowserSecuritySeverityCount[];
  directness: BrowserSecurityDirectnessCounts;
}) {
  const totals = severityTotals(severities);
  const total = totals.reduce((sum, item) => sum + item.findings, 0);
  const summary = totals
    .filter((item) => item.findings > 0)
    .map((item) => `${item.severity} ${item.findings.toLocaleString('en-US')}`)
    .join(', ');
  const [active, setActive] = useState<Severity>();
  const dimmed = (severity: Severity) => active !== undefined && active !== severity;
  return (
    <div className="grid gap-3">
      <div
        role="img"
        aria-label={`Open findings by severity: ${summary || 'none'}`}
        className="flex h-4 gap-px overflow-hidden rounded-sm bg-muted"
        onPointerLeave={() => setActive(undefined)}
      >
        {totals
          .filter((item) => item.findings > 0)
          .map((item) => (
            <Tooltip key={item.severity} delayDuration={0} disableHoverableContent>
              <TooltipTrigger asChild>
                <Link
                  to="/security/findings"
                  search={{ severity: item.severity.toLowerCase() }}
                  tabIndex={-1}
                  aria-hidden="true"
                  onPointerEnter={() => setActive(item.severity)}
                  className={cn(
                    'min-w-0.5 transition-opacity duration-150 ease-out',
                    severityFill[item.severity],
                    dimmed(item.severity) && 'opacity-35',
                  )}
                  style={{ flexGrow: item.findings, flexBasis: 0 }}
                />
              </TooltipTrigger>
              <TooltipContent sideOffset={4}>
                {item.severity} · {count(item.findings)} open · {share(item.findings, total)}
              </TooltipContent>
            </Tooltip>
          ))}
      </div>
      <ul className="flex flex-wrap gap-x-5 gap-y-1.5">
        {totals.map((item) => (
          <li key={item.severity}>
            <Link
              to="/security/findings"
              search={{ severity: item.severity.toLowerCase() }}
              onPointerEnter={() => setActive(item.severity)}
              onPointerLeave={() => setActive(undefined)}
              onFocus={() => setActive(item.severity)}
              onBlur={() => setActive(undefined)}
              className={cn(
                'inline-flex items-center gap-1.5 rounded-sm transition-opacity duration-150 ease-out hover:underline',
                item.findings === 0 && 'text-muted-foreground',
                active === item.severity && 'underline',
                dimmed(item.severity) && 'opacity-60',
              )}
            >
              <span aria-hidden="true" className={cn('size-2.5 rounded-[3px]', severityFill[item.severity])} />
              {item.severity}
              <span className="font-semibold tabular">{item.findings.toLocaleString('en-US')}</span>
            </Link>
          </li>
        ))}
      </ul>
      <p className="text-muted-foreground">
        {total > 0 && (
          <>
            Direct <span className="text-foreground tabular">{count(directness.direct)}</span> · Transitive{' '}
            <span className="text-foreground tabular">{count(directness.transitive)}</span> · Directness unknown{' '}
            <span className="text-foreground tabular">{count(directness.unknown)}</span>
          </>
        )}
      </p>
    </div>
  );
}
