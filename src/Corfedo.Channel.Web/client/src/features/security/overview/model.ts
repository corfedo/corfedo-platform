import type { BrowserSecuritySeverityCount, BrowserSecurityTrendWeek } from '../../../api/generated';
import { displaySeverity, severities, type Severity } from '../model';

/** Open findings per displayed severity, in severity order; not-calculated counts join Unknown, and every severity is present. */
export function severityTotals(counts: BrowserSecuritySeverityCount[]): { severity: Severity; findings: number }[] {
  return severities.map((severity) => ({
    severity,
    findings: counts.filter((item) => displaySeverity(item.severity) === severity).reduce((sum, item) => sum + Number(item.findings), 0),
  }));
}

/** Changes to open findings over a range of weeks. */
export type TrendTotals = { change: number; new: number; fixed: number; firstIndexed: number; other: number };

/**
 * The range's changes to open findings. Change covers every change except first indexing, so new minus fixed plus other equals
 * it. Other is advisory changes, dismissals, reopened findings, findings found again and the remaining changes.
 */
export function trendTotals(weeks: BrowserSecurityTrendWeek[]): TrendTotals {
  const sum = (value: (week: BrowserSecurityTrendWeek) => number) => weeks.reduce((total, week) => total + value(week), 0);
  const added = sum((week) => Number(week.new)),
    fixed = sum((week) => Number(week.resolved));
  const other = sum(
    (week) => Number(week.redetected) + Number(week.reopened) - Number(week.advisoryResolved) - Number(week.dismissed) + Number(week.other),
  );
  return { change: added - fixed + other, new: added, fixed, firstIndexed: sum((week) => Number(week.firstScan)), other };
}

/** A round upper bound for a chart axis: 1, 2 or 5 times a power of ten, at least the value and at least 1. */
export function axisMax(value: number): number {
  if (value <= 1) return 1;
  const power = 10 ** Math.floor(Math.log10(value));
  return [1, 2, 5, 10].map((step) => step * power).find((bound) => bound >= value)!;
}
