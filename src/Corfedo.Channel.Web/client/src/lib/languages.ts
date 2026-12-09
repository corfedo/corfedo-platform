/*
 * The engine's language labels (corfedo-extract classification) with their display names, the other names `lang:` accepts for them
 * (the aliases of the Gateway's `CodeLanguages`) and, for labels whose name the icon theme does not know, a file name that has the
 * label's icon. Unknown labels display as reported.
 */
const labels: Record<string, { name: string; aliases?: string[]; iconFile?: string }> = {
  asciidoc: { name: 'AsciiDoc' },
  assembly: { name: 'Assembly', iconFile: 'x.asm', aliases: ['asm'] },
  autoconf: { name: 'Autoconf', iconFile: 'configure.ac' },
  batch: { name: 'Batch', iconFile: 'x.bat' },
  c: { name: 'C' },
  clojure: { name: 'Clojure' },
  cmake: { name: 'CMake' },
  cpp: { name: 'C++', aliases: ['c++', 'cxx'] },
  csharp: { name: 'C#', aliases: ['c#', 'cs'] },
  css: { name: 'CSS' },
  d: { name: 'D' },
  dart: { name: 'Dart' },
  diff: { name: 'Diff' },
  dockerfile: { name: 'Dockerfile', aliases: ['docker'] },
  dotenv: { name: 'Dotenv', iconFile: '.env' },
  ejs: { name: 'EJS' },
  elixir: { name: 'Elixir', aliases: ['ex'] },
  erlang: { name: 'Erlang', aliases: ['erl'] },
  fsharp: { name: 'F#', aliases: ['f#', 'fs'] },
  gettext: { name: 'Gettext', iconFile: 'x.po' },
  gitattributes: { name: 'Git attributes', iconFile: '.gitattributes' },
  go: { name: 'Go', aliases: ['golang'] },
  gomod: { name: 'Go module', iconFile: 'go.mod' },
  graphql: { name: 'GraphQL' },
  groovy: { name: 'Groovy' },
  handlebars: { name: 'Handlebars' },
  haskell: { name: 'Haskell', aliases: ['hs'] },
  hcl: { name: 'HCL', aliases: ['terraform'] },
  html: { name: 'HTML' },
  ignore: { name: 'Ignore file' },
  ini: { name: 'INI' },
  java: { name: 'Java' },
  javascript: { name: 'JavaScript', aliases: ['js', 'jsx'] },
  jinja: { name: 'Jinja' },
  json: { name: 'JSON' },
  julia: { name: 'Julia' },
  kotlin: { name: 'Kotlin', iconFile: 'x.kt', aliases: ['kt'] },
  latex: { name: 'LaTeX', aliases: ['tex'] },
  less: { name: 'Less' },
  lua: { name: 'Lua' },
  makefile: { name: 'Makefile', aliases: ['make'] },
  markdown: { name: 'Markdown', aliases: ['md'] },
  mermaid: { name: 'Mermaid', iconFile: 'x.mmd', aliases: ['mmd'] },
  nim: { name: 'Nim' },
  nix: { name: 'Nix' },
  nunjucks: { name: 'Nunjucks' },
  'objective-c': { name: 'Objective-C', aliases: ['objc'] },
  'objective-cpp': { name: 'Objective-C++', aliases: ['objective-c++', 'objc++'] },
  ocaml: { name: 'OCaml', iconFile: 'x.ml' },
  perl: { name: 'Perl', aliases: ['pl'] },
  php: { name: 'PHP' },
  powershell: { name: 'PowerShell', aliases: ['pwsh'] },
  prisma: { name: 'Prisma' },
  protobuf: { name: 'Protocol Buffers', iconFile: 'x.proto', aliases: ['proto', 'protocol buffer'] },
  pug: { name: 'Pug' },
  python: { name: 'Python', aliases: ['py'] },
  r: { name: 'R' },
  razor: { name: 'Razor', aliases: ['cshtml'] },
  restructuredtext: { name: 'reStructuredText', iconFile: 'x.rst', aliases: ['rst'] },
  ruby: { name: 'Ruby', aliases: ['rb'] },
  rust: { name: 'Rust', aliases: ['rs'] },
  sass: { name: 'Sass' },
  scala: { name: 'Scala' },
  scss: { name: 'SCSS' },
  shell: { name: 'Shell', iconFile: 'x.sh', aliases: ['sh', 'bash', 'zsh'] },
  sql: { name: 'SQL' },
  starlark: { name: 'Starlark', iconFile: 'x.bzl', aliases: ['bazel'] },
  stylus: { name: 'Stylus' },
  svelte: { name: 'Svelte' },
  svg: { name: 'SVG' },
  swift: { name: 'Swift' },
  tcl: { name: 'Tcl' },
  text: { name: 'Text', aliases: ['plaintext', 'txt'] },
  toml: { name: 'TOML' },
  typescript: { name: 'TypeScript', aliases: ['ts', 'tsx'] },
  typst: { name: 'Typst', iconFile: 'x.typ' },
  vue: { name: 'Vue' },
  xml: { name: 'XML' },
  yaml: { name: 'YAML', aliases: ['yml'] },
  zig: { name: 'Zig' },
};

export const languageName = (label: string) => labels[label]?.name ?? label;

/** A file name with the icon of a label the icon theme does not know by name. */
export const languageIconFile = (label: string) => labels[label]?.iconFile;

/** The label a `lang:` value names: a label or an alias, case-insensitively; undefined for any other value. */
export function languageLabel(value: string) {
  const text = value.toLowerCase();
  return text in labels ? text : Object.keys(labels).find((label) => labels[label].aliases?.includes(text));
}

/**
 * The labels whose label, display name or alias starts with the prefix, case-insensitively: the one the prefix names exactly first,
 * then the others in alphabetical order.
 */
export function languagesMatching(prefix: string) {
  const text = prefix.toLowerCase();
  const exact = languageLabel(text);
  const matching = Object.entries(labels)
    .filter(([label, { name, aliases }]) => [label, name.toLowerCase(), ...(aliases ?? [])].some((value) => value.startsWith(text)))
    .map(([label]) => label);
  return exact ? [exact, ...matching.filter((label) => label !== exact)] : matching;
}
