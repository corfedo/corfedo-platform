import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { Markdown } from './Markdown';
import { StreamingMarkdown } from './StreamingMarkdown';

const answer = `\`Evaluate\` is defined in [DiscountPolicy.cs:42–50](cite:c1) and **has two _callers_**:

1. **checkout-api** builds a quote [QuoteHandler.cs:88–91](cite:c2).
2. **billing-worker** invoices it again.
   - nested *item* with \`code\`

| Service | When | Caches |
| --- | :-: | --- |
| checkout-api | Quote | No |
| billing-worker | Invoice | No |

\`\`\`csharp
public Money Evaluate(Cart cart, Customer customer)
{
    return Money.Min(cart.Total * tier.Rate, tier.Cap);
}
\`\`\`

> A quote with <b>raw</b> HTML <script>alert(1)</script> and <img src=x onerror=alert(1)>.

See [the site](https://example.test/a) or [this](javascript:alert(1)) and [data](data:text/html,x).`;

const reference = (href: string) => <a data-cite={href}>{href}</a>;
// The root's children; newlines between blocks are whitespace in a grid and render nothing.
const inner = (html: string) =>
  html
    .replace(/^<div[^>]*>/, '')
    .replace(/<\/div>$/, '')
    .replace(/>\n</g, '><');

describe('streaming Markdown', () => {
  it('renders every prefix of an answer without raw HTML or unsafe links', () => {
    for (let end = 1; end <= answer.length; end++) {
      const html = renderToStaticMarkup(<StreamingMarkdown text={answer.slice(0, end)} reference={reference} />);
      expect(html).not.toMatch(/<(script|b|img)\b/);
      expect(html).not.toMatch(/href="(javascript|data):/);
      // Unterminated fences render as code frames, never as literal fence markers.
      expect(html).not.toContain('```');
    }
  });

  it('renders the completed answer exactly as completed Markdown does, apart from the words fading in', () => {
    const streamed = renderToStaticMarkup(<StreamingMarkdown text={answer} reference={reference} />);
    const completed = renderToStaticMarkup(<Markdown text={answer} reference={reference} />);
    const unanimated = (html: string) =>
      html
        .replace(/<span data-sd-animate="true" style="[^"]*">([^<]*)<\/span>/g, '$1')
        .replaceAll(' data-sd-animated="true"', '')
        .replace(/<code data-sd-animate="true" style="[^"]*"/g, '<code');
    expect(streamed).toContain('data-sd-animate');
    expect(inner(unanimated(streamed))).toBe(inner(completed));
    expect(unanimated(streamed)).toContain('&lt;script&gt;alert(1)&lt;/script&gt;');
    expect(streamed).toContain('data-cite="cite:c2"');
  });

  it('fades inline code in with its first word', () => {
    const html = renderToStaticMarkup(<StreamingMarkdown text="Call `foo bar` now" />);
    const code = /<code data-sd-animate="true" style="([^"]*)"[^>]*><span data-sd-animate="true" style="([^"]*)">foo <\/span>/.exec(html);
    expect(code?.[1]).toContain('--sd-delay:10ms');
    expect(code?.[1]).toBe(code?.[2]);
    expect(renderToStaticMarkup(<Markdown text="Call `foo` now" />)).toContain('<code class=');
  });

  it('merges citations of one file that follow each other into the first, passing the others as also', () => {
    const merged = (href: string, also: string[]) => (
      <a data-cite={href} data-also={also.join(' ')}>
        {href}
      </a>
    );
    const text = 'See [a](cite:c3:4-9), [b](cite:c3:20-30) [c](cite:c3) and [d](cite:c3:40-41), then [e](cite:c4)[f](cite:c3).';
    for (const html of [
      renderToStaticMarkup(<Markdown text={text} reference={merged} />),
      renderToStaticMarkup(<StreamingMarkdown text={text} reference={merged} />),
    ]) {
      expect(html.match(/data-cite="[^"]*"/g)).toEqual([
        'data-cite="cite:c3:4-9"',
        'data-cite="cite:c3:40-41"',
        'data-cite="cite:c4"',
        'data-cite="cite:c3"',
      ]);
      expect(html.match(/data-also="[^"]*"/g)).toEqual([
        'data-also="cite:c3:20-30 cite:c3"',
        'data-also=""',
        'data-also=""',
        'data-also=""',
      ]);
    }
  });

  it('removes parentheses that hold only citations and keeps those with other text', () => {
    const text =
      'Served by Pages ([README](cite:c12:1-11)). Keys ([a](cite:c1), [b](cite:c2)) and ([cite:c3]). Kept (see [x](cite:c4)) and (a)[y](cite:c5).';
    for (const html of [
      renderToStaticMarkup(<Markdown text={text} reference={reference} />),
      renderToStaticMarkup(<StreamingMarkdown text={text} reference={reference} />),
    ]) {
      const plain = html.replace(/<a [^>]*>.*?<\/a>/g, '@').replace(/<[^>]+>/g, '');
      expect(plain).toBe('Served by Pages @. Keys @, @ and @. Kept (see @) and (a)@.');
    }
  });

  it('passes citations with and without lines to the reference renderer unchanged', () => {
    const html = renderToStaticMarkup(<Markdown text="In [the file](cite:c3) at [the check](cite:c3:40-58)." reference={reference} />);
    expect(html).toContain('data-cite="cite:c3"');
    expect(html).toContain('data-cite="cite:c3:40-58"');
  });

  it('resolves citations written without a label and leaves those in code as text', () => {
    const text =
      'Name: `Policy` ([cite:c1:1-45]), see [cite:c2], line [cite:c5:7] and [cite:c1]. Not `[cite:c3]`, [cite:x1] or [cite:c4](https://example.com).';
    for (const html of [
      renderToStaticMarkup(<Markdown text={text} reference={reference} />),
      renderToStaticMarkup(<StreamingMarkdown text={text} reference={reference} />),
    ]) {
      expect(html.match(/data-cite="[^"]*"/g)).toEqual([
        'data-cite="cite:c1:1-45"',
        'data-cite="cite:c2"',
        'data-cite="cite:c5:7"',
        'data-cite="cite:c1"',
      ]);
      expect(html).toContain('[cite:c3]');
      expect(html).toContain('[cite:x1]');
    }
  });

  it('keeps rendering a 20,000-character answer bounded', () => {
    const long = Array.from({ length: 40 }, (_, index) => `## Part ${index}\n\n${answer}`)
      .join('\n\n')
      .slice(0, 20_000);
    const started = performance.now();
    for (let end = 2_000; end <= long.length; end += 2_000) renderToStaticMarkup(<StreamingMarkdown text={long.slice(0, end)} />);
    expect(performance.now() - started).toBeLessThan(5_000);
  });
});
