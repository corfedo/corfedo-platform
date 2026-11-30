import { describe, expect, it } from 'vitest';
import type { BrowserSecurityTrendWeek } from '../../../api/generated';
import { axisMax, severityTotals, trendTotals } from './model';

describe('severity totals', () => {
  it('folds not-calculated into Unknown and keeps every severity in order', () => {
    expect(
      severityTotals([
        { severity: 'NotCalculated', findings: '2' },
        { severity: 'High', findings: 5 },
        { severity: 'Unknown', findings: 1 },
      ]),
    ).toEqual([
      { severity: 'Critical', findings: 0 },
      { severity: 'High', findings: 5 },
      { severity: 'Medium', findings: 0 },
      { severity: 'Low', findings: 0 },
      { severity: 'None', findings: 0 },
      { severity: 'Unknown', findings: 3 },
    ]);
  });
});

const week = (start: string, open: number, extra: Partial<BrowserSecurityTrendWeek> = {}): BrowserSecurityTrendWeek => ({
  start,
  complete: true,
  open,
  new: 0,
  firstScan: 0,
  resolved: 0,
  advisoryResolved: 0,
  dismissed: 0,
  reopened: 0,
  redetected: 0,
  other: 0,
  ...extra,
});

describe('trend', () => {
  it('totals the range without first indexing, so new, fixed and other changes add up to the change', () => {
    const weeks = [
      week('2026-10-05', 118, { firstScan: 120, resolved: 2 }),
      week('2026-10-12', 116, { new: 3, resolved: '5' }),
      week('2026-10-19', 110, {
        complete: false,
        new: 4,
        resolved: 1,
        advisoryResolved: 9,
        dismissed: 1,
        reopened: 2,
        redetected: 1,
        other: '-2',
      }),
    ];
    const totals = trendTotals(weeks);
    expect(totals).toEqual({ change: -10, new: 7, fixed: 8, firstIndexed: 120, other: -9 });
    expect(totals.change).toBe(Number(weeks[2].open) - totals.firstIndexed);
    expect(trendTotals([week('2026-10-12', 4)])).toEqual({ change: 0, new: 0, fixed: 0, firstIndexed: 0, other: 0 });
  });

  it('rounds axis bounds up to 1, 2 or 5 times a power of ten', () => {
    expect([0, 1, 3, 10, 11, 74_688].map(axisMax)).toEqual([1, 1, 5, 10, 20, 100_000]);
  });
});
