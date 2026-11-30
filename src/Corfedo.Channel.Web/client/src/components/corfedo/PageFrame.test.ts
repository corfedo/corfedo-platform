import { describe, expect, it } from 'vitest';
import { rowGaps } from './PageFrame';

describe('row gaps of a list in the page scroll', () => {
  it('leaves the space of the rows above the first rendered one and below the last', () => {
    expect(
      rowGaps(
        [
          { start: 140, end: 177 },
          { start: 177, end: 214 },
        ],
        30,
        1000,
      ),
    ).toEqual({ before: [110, 0], after: 816 });
  });

  it('keeps the rows in view at their offsets when a row far above them stays rendered', () => {
    expect(
      rowGaps(
        [
          { start: 111, end: 148 },
          { start: 3700, end: 3737 },
          { start: 3737, end: 3774 },
        ],
        0,
        10000,
      ),
    ).toEqual({ before: [111, 3552, 0], after: 6226 });
  });

  it('needs no space without rendered rows beyond the list', () => {
    expect(rowGaps([], 50, 0)).toEqual({ before: [], after: 0 });
  });
});
