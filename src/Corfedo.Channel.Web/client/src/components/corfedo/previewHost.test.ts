import { describe, expect, it } from 'vitest';
import { followed } from './PreviewHost';

describe('preview history', () => {
  it('keeps the shown item and its scroll position for Back', () => {
    expect(followed([], 'finding.a', 120, 'source.b')).toEqual([{ token: 'finding.a', scroll: 120 }]);
    expect(followed([{ token: 'advisory.x', scroll: 0 }], 'finding.a', 40, 'source.b')).toEqual([
      { token: 'advisory.x', scroll: 0 },
      { token: 'finding.a', scroll: 40 },
    ]);
  });

  it('keeps the last 20 items', () => {
    const trail = Array.from({ length: 20 }, (_, index) => ({ token: `finding.${index}`, scroll: index }));
    const next = followed(trail, 'finding.20', 0, 'source.b');
    expect(next).toHaveLength(20);
    expect(next[0].token).toBe('finding.1');
    expect(next.at(-1)).toEqual({ token: 'finding.20', scroll: 0 });
  });

  it('changes nothing when nothing is shown or the shown item is followed', () => {
    const trail = [{ token: 'advisory.x', scroll: 0 }];
    expect(followed(trail, undefined, 0, 'source.b')).toBe(trail);
    expect(followed(trail, 'source.b', 10, 'source.b')).toBe(trail);
  });
});
