import type { ThemeRegistration } from 'shiki/core';

/*
 * The Corfedo syntax palette. Role colors are the `--syntax-*` CSS
 * variables in styles/app.css, so one theme serves light and dark and follows the active Corfedo theme.
 */
export const syntaxRoles = ['text', 'comment', 'keyword', 'string', 'constant', 'function', 'type', 'tag'] as const;
export type SyntaxRole = (typeof syntaxRoles)[number];

const color = (role: SyntaxRole) => `var(--syntax-${role})`;

/** TextMate scopes per role. The most specific matching selector wins, so operators stay plain text. */
const scopes: Record<SyntaxRole, string[]> = {
  text: ['variable', 'variable.parameter', 'punctuation', 'keyword.operator', 'meta.embedded', 'source', 'string.unquoted.argument'],
  comment: ['comment', 'punctuation.definition.comment', 'string.comment'],
  keyword: [
    'keyword',
    'storage',
    'storage.type',
    'storage.modifier',
    'keyword.control',
    'keyword.operator.new',
    'keyword.operator.expression',
    'keyword.operator.word',
    'keyword.operator.logical.python',
    'markup.heading',
  ],
  string: ['string', 'string.regexp', 'constant.character.escape', 'punctuation.definition.string', 'markup.inline.raw'],
  constant: [
    'constant',
    'constant.numeric',
    'constant.language',
    'support.constant',
    'variable.language',
    'variable.other.constant',
    'variable.other.enummember',
    'variable.other.property',
    'variable.other.object.property',
    'support.variable.property',
    'support.type.property-name',
    'meta.object-literal.key',
    'variable.other.key',
    'entity.other.attribute-name',
  ],
  function: ['entity.name.function', 'support.function', 'meta.function-call entity.name.function'],
  type: [
    'entity.name.type',
    'entity.name.class',
    'entity.name.namespace',
    'entity.name.section',
    'entity.other.inherited-class',
    'support.type',
    'support.class',
  ],
  tag: ['entity.name.tag', 'support.class.component'],
};

export const syntaxTheme: ThemeRegistration = {
  name: 'corfedo',
  type: 'light',
  fg: color('text'),
  bg: 'transparent',
  settings: [
    { settings: { foreground: color('text'), background: 'transparent' } },
    ...Object.entries(scopes).map(([role, scope]) => ({ scope, settings: { foreground: color(role as SyntaxRole) } })),
  ],
};
