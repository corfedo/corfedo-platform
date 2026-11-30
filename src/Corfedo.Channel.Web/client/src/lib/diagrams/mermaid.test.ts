import { describe, expect, it } from 'vitest';
import { fitDiagram } from './mermaid';

describe('fitting a diagram', () => {
  it('keeps a small diagram at its natural size and shrinks the inline viewport to it', () => {
    expect(fitDiagram({ width: 300, height: 200 }, 768, { windowHeight: 1000 })).toEqual({ scale: 1, height: 264 });
  });

  it('lets a tall inline diagram use three quarters of the window before shrinking it', () => {
    expect(fitDiagram({ width: 400, height: 686 }, 768, { windowHeight: 1000 })).toEqual({ scale: 1, height: 750 });
    const { scale, height } = fitDiagram({ width: 400, height: 1372 }, 768, { windowHeight: 1000 });
    expect(scale).toBe(0.5);
    expect(height).toBe(750);
  });

  it('keeps at least 480 pixels inline on a short window', () => {
    expect(fitDiagram({ width: 400, height: 832 }, 768, { windowHeight: 400 })).toEqual({ scale: 0.5, height: 480 });
  });

  it('fits a wide diagram to the width and never below the minimum zoom', () => {
    expect(fitDiagram({ width: 1472, height: 100 }, 768, { windowHeight: 1000 }).scale).toBe(0.5);
    expect(fitDiagram({ width: 100_000, height: 100 }, 768, { windowHeight: 1000 }).scale).toBe(0.1);
  });

  it('fills the fullscreen viewport', () => {
    expect(fitDiagram({ width: 400, height: 1872 }, 1200, { fill: 1000 })).toEqual({ scale: 0.5, height: 1000 });
  });
});
