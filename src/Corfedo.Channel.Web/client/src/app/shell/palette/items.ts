import type { LucideIcon } from 'lucide-react';
import { repositoryParam } from '../../../features/repositories/address';
import type { SettingsGroup, SettingsPath } from '../../../features/settings/sections';

/*
 * Command palette entries: actions, pages, the settings sections the actor may manage,
 * repositories by name, conversations by title and, after `cve:`, advisories by ID or alias. Pages and actions filter here;
 * repositories, conversations and advisories arrive from lookups.
 */

export type PaletteTarget =
  | { to: '/' }
  | { to: '/search'; search: { q: string } }
  | { to: '/repositories/$repository'; params: { repository: string } }
  | { to: '/threads/$threadId'; params: { threadId: string } }
  | { to: '/security/advisories/$advisoryId'; params: { advisoryId: string } }
  | { to: PagePath | SettingsPath };

export type PaletteKind = 'new' | 'search' | 'symbol' | 'page' | 'settings' | 'repository' | 'conversation' | 'advisory';
/**
 * A destination to open, the action that copies the setup prompt, a question to ask Corfedo, or a search tip that inserts its prefix.
 * A settings section carries its sidebar icon.
 */
export type PaletteItem = { key: string; group: string; label: string; detail?: string } & (
  | { kind: PaletteKind; target: PaletteTarget; icon?: LucideIcon }
  | { kind: 'copy-setup-prompt' }
  | { kind: 'ask'; question: string }
  | { kind: 'tip'; prefix: string }
);

/** Prefixes that narrow the palette to one kind of entry. */
export type PalettePrefix = 'ask' | 'repo' | 'sym' | 'cve';
const tips: { prefix: PalettePrefix; label: string }[] = [
  { prefix: 'ask', label: 'Ask Corfedo a question' },
  { prefix: 'repo', label: 'Find a repository' },
  { prefix: 'sym', label: 'Search for a symbol' },
  { prefix: 'cve', label: 'Find an advisory by ID or alias' },
];

/** The prefix the typed text starts with, ignoring case, and the text after it. */
export function parsePalette(text: string): { prefix?: PalettePrefix; rest: string } {
  const match = /^\s*(ask|repo|sym|cve):\s*/i.exec(text);
  return match ? { prefix: match[1].toLowerCase() as PalettePrefix, rest: text.slice(match[0].length).trim() } : { rest: text.trim() };
}

/** The question Shift+Enter asks: the typed text without an `ask:` prefix; empty when nothing is typed. */
export function askedQuestion(text: string) {
  const parsed = parsePalette(text);
  return parsed.prefix === 'ask' ? parsed.rest : text.trim();
}

type PagePath =
  | '/search'
  | '/repositories'
  | '/security'
  | '/security/packages'
  | '/threads'
  | '/connect'
  | '/connect/cli'
  | '/connect/sdk'
  | '/connect/api'
  | '/account/connections'
  | '/settings';
type Page = { label: string; target: PaletteTarget; detail?: string; main?: boolean };

// Every page is shown to every member except the settings overview, which needs a settings section the actor may manage.
const pages: Page[] = [
  { label: 'Code search', target: { to: '/search' }, main: true },
  { label: 'Repositories', target: { to: '/repositories' }, main: true },
  { label: 'Security', target: { to: '/security' }, main: true },
  { label: 'Packages', detail: 'Security', target: { to: '/security/packages' } },
  { label: 'Conversations', target: { to: '/threads' }, main: true },
  { label: 'Connect', target: { to: '/connect' }, main: true },
  { label: 'CLI', detail: 'Connect', target: { to: '/connect/cli' } },
  { label: 'SDKs', detail: 'Connect', target: { to: '/connect/sdk' } },
  { label: 'API', detail: 'Connect', target: { to: '/connect/api' } },
  { label: 'Connections', detail: 'Account', target: { to: '/account/connections' } },
  { label: 'Settings', target: { to: '/settings' }, main: true },
];

/** Words that also find Ask Corfedo AI, which starts a new conversation. */
const newConversationTerms = 'new conversation chat';

/** Entries shown from each lookup, and before typing, recent conversations. */
export const paletteLimit = 5;
/** The longest text sent to a lookup; the conversation list filter accepts at most this many characters. */
export const lookupLength = 200;

/** The text a lookup is issued for: the typed text after any prefix, trimmed and bounded; empty means no lookup. */
export function lookupText(text: string) {
  return parsePalette(text).rest.slice(0, lookupLength);
}

/** Whether every word of `query` occurs in `label` or `detail`, ignoring case. */
export function matches(query: string, label: string, detail = '') {
  const haystack = `${label} ${detail}`.toLocaleLowerCase();
  return query
    .toLocaleLowerCase()
    .split(/\s+/)
    .filter(Boolean)
    .every((word) => haystack.includes(word));
}

/**
 * The palette's entries in group order for the typed `text`. Before typing: Ask Corfedo AI, `recent` conversations, the main pages and
 * the search tips. While typing: the matching actions, a search for the text, matching pages and `settings` sections (by label, then by
 * group or terms), then the `repositories` and `conversations` a lookup returned whose name or title contains the text. `inSettings`: the actor
 * is in Settings, where the sidebar lists the sections, so their matches lead while typing. A prefix narrows the entries:
 * `ask:` to asking the question, `repo:` to repositories, `sym:` to a symbol search and `cve:` to the `advisories` a lookup returned.
 */
export function paletteItems({
  text,
  settings,
  inSettings = false,
  recent,
  repositories,
  conversations,
  advisories = [],
  setupPrompt = false,
  securityReadable = false,
}: {
  text: string;
  /** The settings groups with the sections the actor may manage, as the settings sidebar shows them. */
  settings: readonly SettingsGroup[];
  inSettings?: boolean;
  /** Whether the actor may read security data of some repository, which `cve:` needs; without it `cve:` is ordinary text. */
  securityReadable?: boolean;
  /** Whether the workspace admits an MCP client, so a setup prompt can be copied. */
  setupPrompt?: boolean;
  recent: readonly { conversationId: string; title: string }[];
  repositories: readonly { repositoryId: string; name: string }[];
  conversations: readonly { conversationId: string; title: string }[];
  advisories?: readonly { displayId: string; matchedToken?: string | null; title?: string | null }[];
}): PaletteItem[] {
  const parsed = parsePalette(text);
  const prefix = parsed.prefix === 'cve' && !securityReadable ? undefined : parsed.prefix;
  const query = prefix ? parsed.rest : text.trim();
  // Lookups match names and titles containing the text, ignoring case; results of an earlier text narrow to that until the lookup answers.
  const contains = (value: string) => value.toLowerCase().includes(lookupText(text).toLowerCase());
  const usable = pages.filter((page) => page.target.to !== '/settings' || (settings.length > 0 && !inSettings));
  const sections = settings.flatMap((group) => group.sections.map((section) => ({ group: group.label, section })));
  const newConversation: PaletteItem = { key: 'action:new', group: 'Actions', label: 'Ask Corfedo AI', kind: 'new', target: { to: '/' } };
  const copySetupPrompt: PaletteItem = {
    key: 'action:setup-prompt',
    group: 'Actions',
    label: 'Copy setup prompt for your agent',
    detail: 'Connect',
    kind: 'copy-setup-prompt',
  };
  const page = (item: Page): PaletteItem => ({
    key: `page:${item.label}:${item.target.to}`,
    group: 'Pages',
    label: item.label,
    detail: item.detail,
    kind: 'page',
    target: item.target,
  });
  const setting = ({ group, section }: (typeof sections)[number]): PaletteItem => ({
    key: `settings:${section.to}`,
    group: 'Settings',
    label: section.label,
    detail: group === section.label ? undefined : group,
    kind: 'settings',
    icon: section.icon,
    target: { to: section.to },
  });
  // Sections whose label matches come before those found by their group or terms.
  const found = sections.filter(({ group, section }) => matches(query, section.label, `Settings ${group} ${section.terms}`));
  const matchingSettings = [
    ...found.filter(({ section }) => matches(query, section.label)),
    ...found.filter(({ section }) => !matches(query, section.label)),
  ].map(setting);
  const conversation =
    (group: string) =>
    (item: { conversationId: string; title: string }): PaletteItem => ({
      key: `conversation:${item.conversationId}`,
      group,
      label: item.title,
      kind: 'conversation',
      target: { to: '/threads/$threadId', params: { threadId: item.conversationId } },
    });
  const repository = (item: { repositoryId: string; name: string }): PaletteItem => ({
    key: `repository:${item.repositoryId}`,
    group: 'Repositories',
    label: item.name,
    kind: 'repository',
    target: { to: '/repositories/$repository', params: { repository: repositoryParam(item) } },
  });
  const ask = (question: string): PaletteItem => ({
    key: 'action:ask',
    group: 'Actions',
    label: `Ask Corfedo “${question}”`,
    kind: 'ask',
    question,
  });
  if (prefix === 'ask') return query ? [ask(query)] : [];
  if (prefix === 'repo')
    return query
      ? repositories
          .filter((item) => contains(item.name))
          .slice(0, paletteLimit)
          .map(repository)
      : [];
  if (prefix === 'sym')
    return query
      ? [
          {
            key: 'action:symbol',
            group: 'Actions',
            label: `Search symbols for “${query}”`,
            kind: 'symbol',
            target: { to: '/search', search: { q: `sym:${query}` } },
          },
        ]
      : [];
  if (prefix === 'cve')
    return query
      ? advisories.slice(0, paletteLimit).map((item): PaletteItem => ({
          key: `advisory:${item.displayId}`,
          group: 'Advisories',
          label: item.matchedToken ? `${item.displayId} (${item.matchedToken})` : item.displayId,
          detail: item.title ?? undefined,
          kind: 'advisory',
          target: { to: '/security/advisories/$advisoryId', params: { advisoryId: item.displayId } },
        }))
      : [];
  const searchTips = tips
    .filter((tip) => tip.prefix !== 'cve' || securityReadable)
    .map((tip): PaletteItem => ({
      key: `tip:${tip.prefix}`,
      group: 'Search tips',
      label: `${tip.prefix}:`,
      detail: tip.label,
      kind: 'tip',
      prefix: `${tip.prefix}:`,
    }));
  if (!query)
    return [
      newConversation,
      ...recent.slice(0, paletteLimit).map(conversation('Recent conversations')),
      ...usable.filter((item) => item.main).map(page),
      ...searchTips,
    ];
  return [
    ...(inSettings ? matchingSettings : []),
    ...(matches(query, newConversation.label, newConversationTerms) ? [newConversation] : []),
    ...(setupPrompt && matches(query, copySetupPrompt.label, copySetupPrompt.detail) ? [copySetupPrompt] : []),
    {
      key: 'action:search',
      group: 'Actions',
      label: `Search code for “${query}”`,
      kind: 'search',
      target: { to: '/search', search: { q: query } },
    },
    ...usable.filter((item) => matches(query, item.label, item.detail)).map(page),
    ...(inSettings ? [] : matchingSettings),
    ...repositories
      .filter((item) => contains(item.name))
      .slice(0, paletteLimit)
      .map(repository),
    ...conversations
      .filter((item) => contains(item.title))
      .slice(0, paletteLimit)
      .map(conversation('Conversations')),
  ];
}
