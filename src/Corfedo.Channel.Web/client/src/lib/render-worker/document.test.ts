import { describe, expect, it } from 'vitest';
import { documentTree } from './document';

const tree = (text: string) => JSON.stringify(documentTree(text));

describe('document tree', () => {
  it('removes scripts, styles, frames, forms, templates, event handlers, classes and styles', () => {
    const json = tree(`<script>alert(1)</script><style>body{display:none}</style>

<iframe src="https://example.test"></iframe><object data="x"></object><embed src="x"><form action="https://example.test"><input name="q"></form>

<template><img src=x onerror=alert(1)></template><noscript><p>no</p></noscript>

<p class="evil" style="position:fixed" onclick="alert(1)" tabindex="1" accesskey="k">kept</p>

<svg><a href="javascript:alert(1)"><text>x</text></a></svg><math><mtext><style><img src=x onerror=alert(1)></style></mtext></math>`);
    expect(json).not.toMatch(/"tagName":"(script|style|iframe|object|embed|form|template|noscript|svg|math)"/);
    expect(json).not.toMatch(/"(on[a-z]+|style|tabIndex|accessKey|action|className)":/);
    expect(json).not.toContain('evil');
    expect(json).not.toContain('display:none');
    expect(json).not.toContain('javascript:');
    expect(json).toContain('"value":"kept"');
  });

  it('drops URLs with schemes outside the allowlist from every URL attribute', () => {
    const json =
      tree(`<a href="javascript:alert(1)">js</a> <a href="data:text/html,x">data</a> <img src="data:image/png;base64,AAAA" alt="inline">

<blockquote cite="javascript:alert(1)">quote</blockquote> <q cite="vbscript:x">q</q> <del cite="https://example.test/why">old</del>`);
    expect(json).not.toMatch(/(javascript|data|vbscript):/);
    expect(json).toContain('"cite":"https://example.test/why"');
  });

  it('keeps a picture as its fallback image without source candidates', () => {
    const json = tree(`<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://example.test/dark.png">
  <img src="logo.png" alt="Logo">
</picture>`);
    expect(json).not.toMatch(/"source"|srcSet|dark\.png/);
    expect(json).toContain('"src":"logo.png"');
  });

  it('keeps source positions, which heading anchors are keyed by', () => {
    expect(documentTree('# Title').children[0]).toMatchObject({ tagName: 'h1', position: { start: { offset: 0 } } });
  });
});
