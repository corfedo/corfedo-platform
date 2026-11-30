import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { SyntaxLine } from './Syntax';

// Line 0 `  if (x) y;`: keyword `if` at 2, constant `x` at 6; the rest of the line has no tokens. Line 1 has none.
const tokens = { index: Uint32Array.of(0, 9, 9), flat: Uint32Array.of(0, 2, 0, 2, 2, 2, 6, 1, 4) };
const html = (line: number, text: string, matches?: [number, number][]) =>
  renderToStaticMarkup(<SyntaxLine text={text} tokens={tokens} line={line} matches={matches} />);

describe('syntax line', () => {
  it('colors role tokens and keeps text the tokens do not cover', () => {
    expect(html(0, '  if (x) y;')).toBe(
      '<span>  </span><span class="syn-keyword">if</span><span> (</span><span class="syn-constant">x</span><span>) y;</span>',
    );
    expect(html(1, 'plain')).toBe('<span>plain</span>');
  });

  it('splits colored segments at match boundaries', () => {
    expect(html(0, '  if (x) y;', [[3, 7]])).toBe(
      '<span>  </span><span class="syn-keyword">i</span>' +
        '<mark class="rounded-[2px] bg-match underline decoration-match-underline decoration-2 underline-offset-[3px] syn-keyword">f</mark>' +
        '<mark class="rounded-[2px] bg-match underline decoration-match-underline decoration-2 underline-offset-[3px]"> (</mark>' +
        '<mark class="rounded-[2px] bg-match underline decoration-match-underline decoration-2 underline-offset-[3px] syn-constant">x</mark>' +
        '<span>) y;</span>',
    );
  });

  it('renders plain text without tokens', () => {
    expect(renderToStaticMarkup(<SyntaxLine text="  if (x)" tokens={undefined} line={0} />)).toBe('  if (x)');
  });
});
