import { describe, expect, it } from 'vitest';
import { countText } from './Pager';

const n = (value: number) => value.toLocaleString('en-US');

describe('page count', () => {
  it('shows the page range when the trail knows the position, and the total alone otherwise', () => {
    expect(countText({ offset: 40, rows: 20, total: 1234, capped: false })).toBe(`41–60 of ${n(1234)}`);
    expect(countText({ offset: undefined, rows: 20, total: 1234, capped: false })).toBe(`${n(1234)} total`);
  });
  it('says "more than" at the cap', () => {
    expect(countText({ offset: 0, rows: 50, total: 10000, capped: true })).toBe(`1–50 of more than ${n(10000)}`);
    expect(countText({ offset: undefined, rows: 50, total: 10000, capped: true })).toBe(`More than ${n(10000)}`);
  });
});
