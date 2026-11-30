import { describe, expect, it } from 'vitest';
import { previewBoundsBeside } from './PreviewAside';

describe('preview panel bounds beside content', () => {
  it('keeps the panel bounds without a content minimum or before the row is measured', () => {
    expect(previewBoundsBeside(2000, undefined).max).toBe(960);
    expect(previewBoundsBeside(undefined, 480).max).toBe(960);
  });

  it('lowers the maximum to leave the content its minimum width', () => {
    expect(previewBoundsBeside(2000, 480)).toEqual({ initial: 560, min: 360, max: 960 });
    expect(previewBoundsBeside(1200, 480).max).toBe(720);
  });

  it('never lowers the maximum below the panel minimum', () => {
    expect(previewBoundsBeside(700, 480).max).toBe(360);
  });
});
