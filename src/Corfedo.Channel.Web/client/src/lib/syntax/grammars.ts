import type { HighlighterCore, LanguageRegistration } from 'shiki/core';
import type { HighlightLanguage } from './languages';
import { syntaxTheme } from './palette';

/* The grammar of each highlighted language label, loaded in the render worker on first use and bundled with the application. */
const grammars: Record<HighlightLanguage, () => Promise<{ default: LanguageRegistration[] }>> = {
  asciidoc: () => import('shiki/langs/asciidoc.mjs'),
  assembly: () => import('shiki/langs/asm.mjs'),
  batch: () => import('shiki/langs/bat.mjs'),
  c: () => import('shiki/langs/c.mjs'),
  clojure: () => import('shiki/langs/clojure.mjs'),
  cmake: () => import('shiki/langs/cmake.mjs'),
  cpp: () => import('shiki/langs/cpp.mjs'),
  csharp: () => import('shiki/langs/csharp.mjs'),
  css: () => import('shiki/langs/css.mjs'),
  d: () => import('shiki/langs/d.mjs'),
  dart: () => import('shiki/langs/dart.mjs'),
  diff: () => import('shiki/langs/diff.mjs'),
  dockerfile: () => import('shiki/langs/dockerfile.mjs'),
  dotenv: () => import('shiki/langs/dotenv.mjs'),
  elixir: () => import('shiki/langs/elixir.mjs'),
  erlang: () => import('shiki/langs/erlang.mjs'),
  fsharp: () => import('shiki/langs/fsharp.mjs'),
  gettext: () => import('shiki/langs/po.mjs'),
  go: () => import('shiki/langs/go.mjs'),
  graphql: () => import('shiki/langs/graphql.mjs'),
  groovy: () => import('shiki/langs/groovy.mjs'),
  handlebars: () => import('shiki/langs/handlebars.mjs'),
  haskell: () => import('shiki/langs/haskell.mjs'),
  hcl: () => import('shiki/langs/hcl.mjs'),
  html: () => import('shiki/langs/html.mjs'),
  ini: () => import('shiki/langs/ini.mjs'),
  java: () => import('shiki/langs/java.mjs'),
  javascript: () => import('shiki/langs/javascript.mjs'),
  jinja: () => import('shiki/langs/jinja.mjs'),
  json: () => import('shiki/langs/json.mjs'),
  julia: () => import('shiki/langs/julia.mjs'),
  kotlin: () => import('shiki/langs/kotlin.mjs'),
  latex: () => import('shiki/langs/latex.mjs'),
  less: () => import('shiki/langs/less.mjs'),
  lua: () => import('shiki/langs/lua.mjs'),
  makefile: () => import('shiki/langs/makefile.mjs'),
  markdown: () => import('shiki/langs/markdown.mjs'),
  mermaid: () => import('shiki/langs/mermaid.mjs'),
  nim: () => import('shiki/langs/nim.mjs'),
  nix: () => import('shiki/langs/nix.mjs'),
  'objective-c': () => import('shiki/langs/objective-c.mjs'),
  'objective-cpp': () => import('shiki/langs/objective-cpp.mjs'),
  ocaml: () => import('shiki/langs/ocaml.mjs'),
  perl: () => import('shiki/langs/perl.mjs'),
  php: () => import('shiki/langs/php.mjs'),
  powershell: () => import('shiki/langs/powershell.mjs'),
  prisma: () => import('shiki/langs/prisma.mjs'),
  protobuf: () => import('shiki/langs/proto.mjs'),
  pug: () => import('shiki/langs/pug.mjs'),
  python: () => import('shiki/langs/python.mjs'),
  r: () => import('shiki/langs/r.mjs'),
  razor: () => import('shiki/langs/razor.mjs'),
  restructuredtext: () => import('shiki/langs/rst.mjs'),
  ruby: () => import('shiki/langs/ruby.mjs'),
  rust: () => import('shiki/langs/rust.mjs'),
  sass: () => import('shiki/langs/sass.mjs'),
  scala: () => import('shiki/langs/scala.mjs'),
  scss: () => import('shiki/langs/scss.mjs'),
  shell: () => import('shiki/langs/shellscript.mjs'),
  sql: () => import('shiki/langs/sql.mjs'),
  stylus: () => import('shiki/langs/stylus.mjs'),
  svelte: () => import('shiki/langs/svelte.mjs'),
  svg: () => import('shiki/langs/xml.mjs'),
  swift: () => import('shiki/langs/swift.mjs'),
  tcl: () => import('shiki/langs/tcl.mjs'),
  toml: () => import('shiki/langs/toml.mjs'),
  typescript: () => import('shiki/langs/typescript.mjs'),
  typst: () => import('shiki/langs/typst.mjs'),
  vue: () => import('shiki/langs/vue.mjs'),
  xml: () => import('shiki/langs/xml.mjs'),
  yaml: () => import('shiki/langs/yaml.mjs'),
  zig: () => import('shiki/langs/zig.mjs'),
};

/*
 * A Shiki highlighter with the Corfedo theme and no grammars loaded. The JavaScript regex engine runs under the strict CSP; the
 * Oniguruma engine would need 'wasm-unsafe-eval'.
 */
export const createSyntaxHighlighter = () =>
  Promise.all([import('shiki/core'), import('shiki/engine/javascript')]).then(
    ([{ createHighlighterCore }, { createJavaScriptRegexEngine }]) =>
      createHighlighterCore({ themes: [syntaxTheme], langs: [], engine: createJavaScriptRegexEngine() }),
  );

/** Loads the grammar for an engine label into `core` once and resolves to its Shiki id, the last registration in the module. */
const loaded = new WeakMap<HighlighterCore, Map<string, Promise<string>>>();
export function loadGrammar(core: HighlighterCore, language: HighlightLanguage) {
  let languages = loaded.get(core);
  if (!languages) loaded.set(core, (languages = new Map()));
  let load = languages.get(language);
  if (!load) {
    load = grammars[language]().then(async ({ default: registrations }) => {
      await core.loadLanguage(registrations);
      return registrations.at(-1)!.name;
    });
    languages.set(language, load);
    load.catch(() => languages.delete(language));
  }
  return load;
}
