import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import type { BrowserSecurityTrendRange, BrowserSecurityTrendWeek } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { DataTable, type Column } from '../../../components/corfedo/DataTable';
import { SegmentedControl } from '../../../components/corfedo/SegmentedControl';
import { cn } from '@/lib/utils';
import { formatDate } from '../../../lib/time';
import { trendQuery } from '../data/queries';
import { QueryState } from '../parts';
import { axisMax, trendTotals } from './model';

const ranges = [
  { value: 'Days30', label: '30 days' },
  { value: 'Days90', label: '90 days' },
  { value: 'Months12', label: '12 months' },
] as const;
/** The range the chart opens with; the overview requests it together with its own data. */
export const defaultTrendRange: BrowserSecurityTrendRange = 'Days90';
const views = [
  { value: 'chart', label: 'Chart' },
  { value: 'table', label: 'Table' },
] as const;

// Chart geometry in SVG units: the width stretches to the container, heights are pixels, so only the horizontal scale distorts.
const width = 1000,
  lineHeight = 96,
  gap = 20,
  barHalf = 28;
const barsTop = lineHeight + gap,
  barsMid = barsTop + barHalf,
  height = barsTop + 2 * barHalf;

const n = (value: number | string) => Number(value);
const count = (value: number | string) => Number(value).toLocaleString('en-US');
const signed = (value: number) => (value > 0 ? `+${count(value)}` : value < 0 ? `−${count(-value)}` : '0');

/**
 * Open findings at each week's end as a line, with new findings above and findings resolved by newer indexed code below a
 * shared baseline, on their own scale. Weeks run Monday to Sunday in UTC; the current week is shaded and its line
 * segment dashed while it is incomplete. The range's totals lead the chart and the table view, which lists every series.
 */
export function TrendChart() {
  const scope = useSecurityScope();
  const [range, setRange] = useState<BrowserSecurityTrendRange>(defaultTrendRange);
  const [view, setView] = useState<'chart' | 'table'>('chart');
  const trend = useQuery({ ...trendQuery(scope, range), placeholderData: (previous) => previous });
  const weeks = trend.data?.weeks;
  return (
    <div className="grid gap-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <SegmentedControl label="Range" options={ranges} value={range} onValueChange={setRange} />
        <SegmentedControl label="View" options={views} value={view} onValueChange={setView} />
      </div>
      {!weeks ? (
        <QueryState query={trend} loading="Loading finding history…" />
      ) : (
        <figure className="grid gap-3">
          <figcaption>
            <Totals weeks={weeks} />
          </figcaption>
          {view === 'chart' ? (
            <Chart weeks={weeks} />
          ) : (
            <DataTable
              caption="Findings by week"
              columns={columns}
              rows={weeks}
              rowKey={(week) => week.start}
              bounded
              empty="No history for this period yet."
            />
          )}
        </figure>
      )}
    </div>
  );
}

/**
 * The range's change in open findings and its parts. Change leaves out first indexing, so it shows whether open findings grow
 * or shrink. First indexed and other changes appear only when present, and new, fixed and other changes always add up to the change.
 */
function Totals({ weeks }: { weeks: BrowserSecurityTrendWeek[] }) {
  const totals = trendTotals(weeks);
  if (Object.values(totals).every((value) => value === 0))
    return <p className="text-sm text-muted-foreground">No change in this period.</p>;
  const items = [
    { label: 'Change', value: signed(totals.change) },
    { label: 'New', value: count(totals.new) },
    { label: 'Fixed', value: count(totals.fixed) },
    ...(totals.firstIndexed > 0 ? [{ label: 'First indexed', value: count(totals.firstIndexed), detail: 'not in the change' }] : []),
    ...(totals.other !== 0 ? [{ label: 'Other changes', value: signed(totals.other) }] : []),
  ];
  return (
    <dl className="flex flex-wrap gap-x-8 gap-y-2">
      {items.map((item) => (
        <div key={item.label} className="grid content-start gap-0.5">
          <dt className="text-xs text-muted-foreground">{item.label}</dt>
          <dd className="text-base font-semibold tabular">{item.value}</dd>
          {item.detail && <dd className="text-xs text-muted-foreground">{item.detail}</dd>}
        </div>
      ))}
    </dl>
  );
}

/**
 * The chart for pointer readers; the table view is its accessible form. Pointing at a week marks it with a guide line and a
 * point on the open line, fades the other weeks' bars and shows the week's figures beside the guide at once.
 */
function Chart({ weeks }: { weeks: BrowserSecurityTrendWeek[] }) {
  const [hovered, setHovered] = useState<number>();
  if (weeks.length === 0) return <p className="text-muted-foreground">No history for this period yet.</p>;
  const openMax = axisMax(Math.max(...weeks.map((week) => n(week.open))));
  const flowMax = axisMax(Math.max(...weeks.map((week) => Math.max(n(week.new), n(week.resolved)))));
  const band = width / weeks.length,
    bar = Math.min(band * 0.6, 24);
  const x = (index: number) => band * index + band / 2;
  const y = (open: number) => lineHeight - (open / openMax) * (lineHeight - 2) - 1;
  const points = weeks.map((week, index) => `${x(index)},${y(n(week.open))}`);
  const incomplete = !weeks[weeks.length - 1].complete;
  const solid = incomplete ? points.slice(0, -1) : points;
  const label = 'tabular leading-none';
  return (
    <div className="grid gap-1.5 [--chart-new:color-mix(in_oklab,var(--danger)_55%,var(--card))]">
      <ul className="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground" aria-hidden="true">
        <li className="inline-flex items-center gap-1.5">
          <span className="h-0.5 w-3 rounded-full bg-foreground" />
          Open
        </li>
        <li className="inline-flex items-center gap-1.5">
          <span className="size-2.5 rounded-[3px] bg-[var(--chart-new)]" />
          New
        </li>
        <li className="inline-flex items-center gap-1.5">
          <span className="size-2.5 rounded-[3px] bg-success" />
          Fixed
        </li>
        {incomplete && (
          <li className="inline-flex items-center gap-1.5">
            <span className="size-2.5 rounded-[3px] bg-muted ring-1 ring-border" />
            This week so far
          </li>
        )}
      </ul>
      <div className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-2" aria-hidden="true">
        <div className="relative w-12 text-right text-xs text-muted-foreground" style={{ height }}>
          <span className={cn(label, 'absolute right-0 top-0')}>{openMax.toLocaleString('en-US')}</span>
          <span className={cn(label, 'absolute right-0')} style={{ top: lineHeight - 10 }}>
            0
          </span>
          <span className={cn(label, 'absolute right-0')} style={{ top: barsTop }}>
            +{flowMax.toLocaleString('en-US')}
          </span>
          <span className={cn(label, 'absolute right-0')} style={{ top: height - 10 }}>
            −{flowMax.toLocaleString('en-US')}
          </span>
        </div>
        <div className="relative" onPointerLeave={() => setHovered(undefined)}>
          <svg viewBox={`0 0 ${width} ${height}`} preserveAspectRatio="none" className="block w-full overflow-visible" style={{ height }}>
            {incomplete && <rect x={band * (weeks.length - 1)} y={0} width={band} height={height} className="fill-muted" />}
            <line x1={0} x2={width} y1={lineHeight} y2={lineHeight} className="stroke-border" vectorEffect="non-scaling-stroke" />
            <line x1={0} x2={width} y1={barsMid} y2={barsMid} className="stroke-border" vectorEffect="non-scaling-stroke" />
            {weeks.map((week, index) => {
              const up = (n(week.new) / flowMax) * barHalf,
                down = (n(week.resolved) / flowMax) * barHalf;
              return (
                <g
                  key={week.start}
                  className={cn('transition-opacity duration-150 ease-out', hovered !== undefined && hovered !== index && 'opacity-35')}
                >
                  {up > 0 && <rect x={x(index) - bar / 2} y={barsMid - up} width={bar} height={up} className="fill-[var(--chart-new)]" />}
                  {down > 0 && <rect x={x(index) - bar / 2} y={barsMid} width={bar} height={down} className="fill-success" />}
                </g>
              );
            })}
            {hovered !== undefined && (
              <line
                x1={x(hovered)}
                x2={x(hovered)}
                y1={0}
                y2={height}
                className="stroke-muted-foreground"
                strokeDasharray="3 3"
                vectorEffect="non-scaling-stroke"
              />
            )}
            {solid.length > 1 && (
              <polyline
                points={solid.join(' ')}
                fill="none"
                className="stroke-foreground"
                strokeWidth={2}
                strokeLinejoin="round"
                vectorEffect="non-scaling-stroke"
              />
            )}
            {incomplete && points.length > 1 && (
              <polyline
                points={points.slice(-2).join(' ')}
                fill="none"
                className="stroke-foreground"
                strokeWidth={2}
                strokeDasharray="4 3"
                vectorEffect="non-scaling-stroke"
              />
            )}
            {weeks.map((week, index) => (
              <rect
                key={week.start}
                x={band * index}
                y={0}
                width={band}
                height={height}
                className="fill-transparent"
                onPointerEnter={() => setHovered(index)}
              />
            ))}
          </svg>
          {hovered !== undefined && <WeekPoint week={weeks[hovered]} left={x(hovered) / width} top={y(n(weeks[hovered].open))} />}
        </div>
        <div />
        <div className="flex justify-between text-xs text-muted-foreground tabular">
          <span>Week of {formatDate(weeks[0].start)}</span>
          <span>{incomplete ? 'This week' : `Week of ${formatDate(weeks[weeks.length - 1].start)}`}</span>
        </div>
      </div>
    </div>
  );
}

/**
 * The hovered week's point on the open line and its figures. The point is HTML so the stretched SVG does not distort it; the
 * figures sit on the side of the guide with more room. First indexed and other changes, which have no bars, appear in the weeks
 * they happened.
 */
function WeekPoint({ week, left, top }: { week: BrowserSecurityTrendWeek; left: number; top: number }) {
  const swatch = 'size-2.5 shrink-0 rounded-[3px]';
  const other = trendTotals([week]).other;
  return (
    <>
      <span
        className="pointer-events-none absolute size-2 -translate-1/2 rounded-full bg-foreground ring-2 ring-card"
        style={{ left: `${left * 100}%`, top }}
      />
      <div
        className={cn(
          'pointer-events-none absolute top-0 z-10 grid w-max gap-1 rounded-sm bg-foreground px-3 py-1.5 text-xs text-background',
          left > 0.5 ? '-translate-x-full -ml-2' : 'ml-2',
        )}
        style={{ left: `${left * 100}%` }}
      >
        <span className="font-medium">{week.complete ? `Week of ${formatDate(week.start)}` : 'This week so far'}</span>
        <span className="grid grid-cols-[auto_1fr_auto] items-center gap-x-1.5 gap-y-0.5 tabular">
          <span className="h-0.5 w-2.5 rounded-full bg-background" />
          Open<span className="text-right font-semibold">{count(week.open)}</span>
          <span className={cn(swatch, 'bg-[var(--chart-new)]')} />
          New<span className="text-right">{count(week.new)}</span>
          <span className={cn(swatch, 'bg-success')} />
          Fixed<span className="text-right">{count(week.resolved)}</span>
          {n(week.firstScan) > 0 && (
            <>
              <span />
              First indexed<span className="text-right">{count(week.firstScan)}</span>
            </>
          )}
          {other !== 0 && (
            <>
              <span />
              Other changes<span className="text-right">{signed(other)}</span>
            </>
          )}
        </span>
      </div>
    </>
  );
}

const columns: Column<BrowserSecurityTrendWeek>[] = [
  {
    header: 'Week of',
    type: 'date',
    primary: true,
    cell: (week) => (
      <>
        {formatDate(week.start)}
        {!week.complete && <span className="ml-1.5 text-xs">so far</span>}
      </>
    ),
  },
  { header: 'Open', type: 'number', cell: (week) => <span className="font-semibold">{count(week.open)}</span> },
  { header: 'New', type: 'number', cell: (week) => count(week.new) },
  { header: 'First indexed', type: 'number', cell: (week) => count(week.firstScan) },
  { header: 'Fixed', type: 'number', cell: (week) => count(week.resolved) },
  { header: 'Advisory changed', type: 'number', cell: (week) => count(week.advisoryResolved) },
  { header: 'Dismissed', type: 'number', cell: (week) => count(week.dismissed) },
  { header: 'Reopened', type: 'number', cell: (week) => count(week.reopened) },
  { header: 'Found again', type: 'number', cell: (week) => count(week.redetected) },
  { header: 'Other', type: 'number', cell: (week) => count(week.other) },
];
