import { useContext } from 'react';
import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { DocumentTree, Markdown, MarkdownBoundary, MarkdownLinked, type ImageSize } from './Markdown';
import { documentTree } from '@/lib/render-worker/document';

function Image({ src, alt, size }: { src: string; alt: string; size: ImageSize }) {
  const linked = useContext(MarkdownLinked);
  return <img data-src={src} alt={alt} width={size.width} height={size.height} data-linked={linked || undefined} />;
}
const image = (src: string, alt: string, size: ImageSize) => <Image src={src} alt={alt} size={size} />;
const relativeLink = (href: string, children: React.ReactNode) => <a data-path={href}>{children}</a>;
/** A stored document as the page renders it from the render worker's tree. */
const document = (text: string) =>
  renderToStaticMarkup(<DocumentTree tree={documentTree(text)} text={text} image={image} relativeLink={relativeLink} />);
const answer = (text: string) => renderToStaticMarkup(<Markdown text={text} image={image} />);

describe('GitHub alerts', () => {
  it('renders the five types, in any case, with their label and without the marker', () => {
    for (const [marker, label] of [
      ['NOTE', 'Note'],
      ['tip', 'Tip'],
      ['Important', 'Important'],
      ['WARNING', 'Warning'],
      ['Caution', 'Caution'],
    ]) {
      const html = answer(`> [!${marker}]\n> Read **this** first.`);
      expect(html).toContain(`</svg>${label}</p>`);
      expect(html).toContain('Read <strong>this</strong> first.');
      expect(html).not.toContain('[!');
      expect(html).not.toContain('<blockquote');
    }
  });

  it('accepts the marker followed by a hard break or a separate paragraph', () => {
    expect(document('> [!NOTE]  \n> Text')).toContain('Note</p>\n<p>Text</p>');
    expect(document('> [!NOTE]\n>\n> Text')).toContain('Note</p>\n<p>Text</p>');
  });

  it('leaves quotes as quotes when the marker is not alone on the first line, unknown or nested', () => {
    for (const text of ['> [!NOTE] Text on the same line', '> [!DANGER]\n> Text', '> Text\n> [!NOTE]', '- item\n\n  > [!NOTE]\n  > Text']) {
      const html = document(text);
      expect(html).toContain('<blockquote');
      expect(html).not.toContain('Note</p>');
    }
  });

  it('does not recognize a marker written inside an HTML blockquote', () => {
    const html = document('<blockquote><p>[!NOTE]\nText</p></blockquote>');
    expect(html).toContain('<blockquote');
    expect(html).toContain('[!NOTE]');
  });
});

describe('raw HTML in documents', () => {
  it('shows as literal text outside documents', () => {
    const html = answer('<p align="center"><b>bold</b></p>');
    expect(html).toContain('&lt;p align=&quot;center&quot;&gt;');
    expect(html).not.toContain('<b>');
  });

  it('renders GitHub README markup: alignment, sizes, details, kbd, sup and sub', () => {
    const html = document(`<p align="center"><img src="logo.png" alt="Logo" width="200" height="80"></p>

<h1 align="center">Title</h1>

<div align="right">right</div>

<details><summary>More</summary>

Hidden **text**

</details>

Press <kbd>Ctrl</kbd>, x<sup>2</sup>, H<sub>2</sub>O<br>next`);
    expect(html).toContain('<p class="text-center"><img data-src="logo.png" alt="Logo" width="200" height="80"/></p>');
    expect(html).toMatch(/<h1 id="user-content-title" class="[^"]*text-center">Title<\/h1>/);
    expect(html).toContain('<div class="grid gap-4 text-right">right</div>');
    expect(html).toMatch(/<details class="[^"]*"><summary>More<\/summary>\s*<p>Hidden <strong>text<\/strong><\/p>\s*<\/details>/);
    expect(html).toContain('<kbd class="rounded-xs border px-1 font-mono text-code">Ctrl</kbd>');
    expect(html).toContain('x<sup>2</sup>, H<sub>2</sub>O<br/>next');
  });

  it('drops unsafe link and image URLs and keeps safe ones through the shared link renderer', () => {
    const html = document(`<a href="javascript:alert(1)">js</a> <a href="data:text/html,x">data</a> <a href="vbscript:x">vb</a>
<a href="https://example.test/x">web</a> <a href="docs/guide.md">guide</a> <a href="#install">install</a>
<img src="data:image/png;base64,AAAA" alt="inline"> <img src="javascript:alert(1)" alt="js-image">`);
    expect(html).not.toMatch(/href="(javascript|data|vbscript):/);
    expect(html).not.toMatch(/data-src="(javascript|data):/);
    expect(html).toContain('<a href="https://example.test/x" target="_blank" rel="noopener noreferrer nofollow"');
    expect(html).toContain('<a data-path="docs/guide.md">guide</a>');
    expect(html).toContain('<a href="#user-content-install"');
  });

  it('prefixes ids and names so they cannot clobber application elements, and keeps named anchors as targets', () => {
    const html = document('<a name="install"></a><span id="root">x</span>\n\n[Install](#install)');
    expect(html).toContain('<a id="user-content-install"></a>');
    expect(html).toContain('<span id="user-content-root">x</span>');
    expect(html).toContain('href="#user-content-install"');
  });

  it('keeps an alert attribute only with a known type; raw HTML carrying it renders as an alert, which is presentation only', () => {
    expect(document('<blockquote data-alert="script">x</blockquote>')).toContain('<blockquote');
    expect(document('<blockquote data-alert="note">x</blockquote>')).toContain('Note</p>');
  });

  it('renders a raw pre as preformatted text and a fenced block as a code frame', () => {
    expect(document('<pre>a  b\n c</pre>')).toContain('<pre class="overflow-x-auto font-mono text-code whitespace-pre">a  b\n c</pre>');
    expect(document('```ts\nconst a = 1;\n```')).not.toContain('<pre class="overflow-x-auto');
  });

  it('marks images inside links, so an external badge renders as the link label', () => {
    const html = document('[![build](https://img.example.test/b.svg)](https://ci.example.test) ![plain](https://img.example.test/p.svg)');
    expect(html).toContain('<img data-src="https://img.example.test/b.svg" alt="build" data-linked="true"/>');
    expect(html).toContain('<img data-src="https://img.example.test/p.svg" alt="plain"/>');
  });
});

describe('GFM in documents', () => {
  it('keeps tables, task lists, footnotes, strikethrough and code with one user-content- prefix', () => {
    const html = document(`| a | b |
| :-: | --- |
| 1 | 2 |

- [x] done
- [ ] open

Text with a note[^1] and ~~old~~ \`code\`.

[^1]: The note.`);
    expect(html).toContain('<table');
    expect(html).toMatch(/<td style="text-align:center"[^>]*>1<\/td>/);
    expect(html).toContain('<ul class="grid gap-1 list-none pl-1">');
    expect(html).toMatch(/<input type="checkbox" disabled=""[^>]*checked=""/);
    expect(html).toContain('<del>old</del>');
    expect(html).not.toContain('user-content-user-content-');
  });

  it('gives footnotes and their references the ids their links target, in documents and elsewhere', () => {
    for (const html of [document('A note[^1].\n\n[^1]: The note.'), answer('A note[^1].\n\n[^1]: The note.')]) {
      const label = /<a href="#user-content-fn-1" id="user-content-fnref-1" aria-describedby="([^"]+)"/.exec(html)?.[1];
      expect(label).toMatch(/footnote-label$/);
      expect(html).toContain(`<h2 id="${label}"`);
      expect(html).toMatch(/<li id="user-content-fn-1"/);
      expect(html).toMatch(/<a href="#user-content-fnref-1" [^>]*>↩<\/a>/);
    }
  });

  it('renders a 256 KiB document of HTML nested 500 deep within a bounded time', () => {
    const nested = '<div><details><summary>s</summary><p align="center"><b><i>x</i></b></p>'.repeat(100) + '</details></div>'.repeat(100);
    const text = (nested + '\n\n> [!NOTE]\n> n\n\n').repeat(Math.ceil(262144 / nested.length)).slice(0, 262144);
    const started = performance.now();
    document(text);
    expect(performance.now() - started).toBeLessThan(5000);
  });
});

describe('rendering failures', () => {
  const props = { text: 'a <b>text</b>', className: 'root', children: <p>formatted</p> };

  it('renders the content until rendering fails, then the text without formatting', () => {
    const boundary = new MarkdownBoundary(props);
    boundary.state = { ...boundary.state, ...MarkdownBoundary.getDerivedStateFromProps(props, boundary.state) };
    expect(renderToStaticMarkup(<>{boundary.render()}</>)).toBe('<p>formatted</p>');
    boundary.state = { ...boundary.state, ...MarkdownBoundary.getDerivedStateFromError() };
    expect(MarkdownBoundary.getDerivedStateFromProps(props, boundary.state)).toBeNull();
    const html = renderToStaticMarkup(<>{boundary.render()}</>);
    expect(html).toContain('<div class="root">');
    expect(html).toContain('<pre class="font-sans whitespace-pre-wrap">a &lt;b&gt;text&lt;/b&gt;</pre>');
  });

  it('shows a document as its loading state until the render worker parses it', () => {
    expect(renderToStaticMarkup(<Markdown text="# Title" document loading="Loading README…" />)).toContain('Loading README…');
  });

  it('renders a new text again', () => {
    expect(MarkdownBoundary.getDerivedStateFromProps({ ...props, text: 'other' }, { text: props.text, failed: true })).toEqual({
      text: 'other',
      failed: false,
    });
  });
});
