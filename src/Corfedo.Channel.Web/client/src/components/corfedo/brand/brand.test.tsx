import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { BrandMark } from './BrandMark';
import { marks, type MarkName } from './marks';

describe('brand marks', () => {
  it('render every mark as a hidden foreground svg without a title', () => {
    for (const mark of Object.keys(marks) as MarkName[]) {
      const html = renderToStaticMarkup(<BrandMark mark={mark} className="size-5" />);
      expect(html, mark).toMatch(/^<svg [^>]*fill="currentColor"/);
      expect(html, mark).toContain('aria-hidden="true"');
      expect(html, mark).toContain('text-foreground size-5');
      expect(html, mark).not.toContain('<title');
    }
  });
});
