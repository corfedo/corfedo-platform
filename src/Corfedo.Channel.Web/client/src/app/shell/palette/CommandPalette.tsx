import { useEffect, useId, useRef, useState, type KeyboardEvent } from 'react';
import { useNavigate } from '@tanstack/react-router';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import {
  BracesIcon,
  ClipboardCopyIcon,
  FolderGit2Icon,
  KeyRoundIcon,
  LightbulbIcon,
  Loader2Icon,
  MessageSquareIcon,
  MessagesSquareIcon,
  PlugIcon,
  PlusIcon,
  SearchCodeIcon,
  SearchIcon,
  SettingsIcon,
  ShieldAlertIcon,
  ShieldCheckIcon,
  type LucideIcon,
} from 'lucide-react';
import { useSecurityScope } from '../../context';
import { tenantQuery } from '../../../features/access/queries';
import { recentQuery } from '../../../features/conversations/data/queries';
import { copyStatus, useSetupPrompt } from '../../../features/connect/SetupPromptPill';
import type { SettingsGroup } from '../../../features/settings/sections';
import { useCopy } from '@/components/corfedo/CodeSnippet';
import { CorfedoMark } from '@/components/corfedo/brand/CorfedoMark';
import { askedQuestion, lookupText, paletteItems, parsePalette, type PaletteItem } from './items';
import { paletteAdvisoriesQuery, paletteConversationsQuery, paletteRepositoriesQuery } from './queries';
import { Dialog, DialogContent, DialogTitle } from '@/components/ui/dialog';
import { cn } from '@/lib/utils';

/** Typing settles this long before a lookup is issued. */
const settle = 150;

const pageIcons: [string, LucideIcon][] = [
  ['/search', SearchCodeIcon],
  ['/repositories', FolderGit2Icon],
  ['/security', ShieldCheckIcon],
  ['/threads', MessagesSquareIcon],
  ['/connect', PlugIcon],
  ['/account', KeyRoundIcon],
  ['/settings', SettingsIcon],
];
// Asking Corfedo shows the Corfedo mark, as every Ask Corfedo action does.
const AskIcon = () => <CorfedoMark className="text-primary-accent" />;
function icon(item: PaletteItem) {
  if (item.kind === 'copy-setup-prompt') return ClipboardCopyIcon;
  if (item.kind === 'ask') return AskIcon;
  if (item.kind === 'tip') return LightbulbIcon;
  if (item.kind === 'symbol') return BracesIcon;
  if (item.kind === 'advisory') return ShieldAlertIcon;
  if (item.kind === 'new') return PlusIcon;
  if (item.kind === 'search') return SearchCodeIcon;
  if (item.kind === 'repository') return FolderGit2Icon;
  if (item.kind === 'conversation') return MessageSquareIcon;
  if (item.icon) return item.icon;
  return pageIcons.find(([prefix]) => item.target.to.startsWith(prefix))?.[1] ?? SearchIcon;
}

/**
 * The command palette: a field over a list of destinations with a footer of key hints.
 * Arrow keys move the highlight, Enter opens it, Shift+Enter asks Corfedo the typed text in a new conversation and Escape closes the
 * palette, returning focus to where it was opened from; an opened destination moves focus to its page heading, a question to the
 * composer. Copying the setup prompt closes the palette, returns focus and announces the copy. A search tip inserts its prefix.
 */
export function CommandPalette({
  open,
  onOpenChange,
  settings,
  inSettings,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  settings: readonly SettingsGroup[];
  inSettings: boolean;
}) {
  const chosen = useRef(false);
  // Where the palette was opened from; closing without a destination returns focus there.
  const opener = useRef<HTMLElement | null>(null);
  const navigate = useNavigate();
  const prompt = useSetupPrompt();
  const [copied, copy] = useCopy(prompt ?? '');
  return (
    <>
      <Dialog open={open} onOpenChange={onOpenChange}>
        <DialogContent
          showCloseButton={false}
          aria-describedby={undefined}
          className="top-[12vh] translate-y-0 gap-0 overflow-hidden p-0 sm:max-w-xl data-[state=closed]:zoom-out-100 data-[state=open]:zoom-in-100"
          onOpenAutoFocus={() => {
            chosen.current = false;
            opener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
          }}
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            if (!chosen.current && opener.current?.isConnected) opener.current.focus();
          }}
        >
          <DialogTitle className="sr-only">Search or jump to</DialogTitle>
          <PaletteBody
            setupPrompt={!!prompt}
            settings={settings}
            inSettings={inSettings}
            onChosen={() => {
              chosen.current = true;
              onOpenChange(false);
            }}
            onCopySetupPrompt={() => {
              void copy();
              onOpenChange(false);
            }}
            onAsk={(question) => {
              chosen.current = true;
              onOpenChange(false);
              void navigate({ to: '/', state: { ask: { question } } }).then(() =>
                requestAnimationFrame(() => document.querySelector<HTMLElement>('#main [data-primary-input]')?.focus()),
              );
            }}
          />
        </DialogContent>
      </Dialog>
      <span role="status" className="sr-only">
        {copyStatus(copied)}
      </span>
    </>
  );
}

// Mounted only while the palette is open, so nothing is looked up while it is closed.
function PaletteBody({
  setupPrompt,
  settings,
  inSettings,
  onChosen,
  onCopySetupPrompt,
  onAsk,
}: {
  setupPrompt: boolean;
  settings: readonly SettingsGroup[];
  inSettings: boolean;
  onChosen: () => void;
  onCopySetupPrompt: () => void;
  onAsk: (question: string) => void;
}) {
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const list = useId();
  const [text, setText] = useState('');
  const [q, setQ] = useState('');
  useEffect(() => {
    const timer = window.setTimeout(() => setQ(lookupText(text)), settle);
    return () => window.clearTimeout(timer);
  }, [text]);
  const tenant = useQuery(tenantQuery(scope)).data;
  const securityReadable = tenant?.repositoryPermissions.includes('SecurityRead') ?? false;
  const prefix = parsePalette(text).prefix;
  const looking = q.length > 0 && lookupText(text).length > 0;
  // A prefix narrows the lookups: `repo:` to repositories, `cve:` to advisories; `ask:` and `sym:` look nothing up.
  const lookRepositories = looking && (!prefix || prefix === 'repo' || (prefix === 'cve' && !securityReadable));
  const lookConversations = looking && (!prefix || (prefix === 'cve' && !securityReadable));
  const lookAdvisories = looking && prefix === 'cve' && securityReadable;
  const recent = useQuery({ ...recentQuery(scope), enabled: !text.trim() });
  const repositories = useQuery({ ...paletteRepositoriesQuery(scope, q), enabled: lookRepositories, placeholderData: keepPreviousData });
  const conversations = useQuery({ ...paletteConversationsQuery(scope, q), enabled: lookConversations, placeholderData: keepPreviousData });
  const advisories = useQuery({ ...paletteAdvisoriesQuery(scope, q), enabled: lookAdvisories, placeholderData: keepPreviousData });
  const items = paletteItems({
    text,
    settings,
    inSettings,
    setupPrompt,
    securityReadable,
    recent: recent.data?.conversations ?? [],
    repositories: lookRepositories ? (repositories.data?.repositories ?? []) : [],
    conversations: lookConversations ? (conversations.data?.conversations ?? []) : [],
    advisories: lookAdvisories ? (advisories.data?.suggestions ?? []) : [],
  });
  const pending =
    (lookRepositories || lookConversations || lookAdvisories) &&
    (lookupText(text) !== q || repositories.isFetching || conversations.isFetching || advisories.isFetching);
  const failed =
    (lookRepositories && repositories.isError) || (lookConversations && conversations.isError) || (lookAdvisories && advisories.isError);
  const input = useRef<HTMLInputElement>(null);

  const [active, setActive] = useState(0);
  useEffect(() => setActive(0), [text]);
  const highlighted = Math.min(active, items.length - 1);
  useEffect(() => {
    document.getElementById(`${list}-${highlighted}`)?.scrollIntoView({ block: 'nearest' });
  }, [list, highlighted]);

  const choose = (item: PaletteItem | undefined) => {
    if (!item) return;
    if (item.kind === 'copy-setup-prompt') {
      onCopySetupPrompt();
      return;
    }
    if (item.kind === 'ask') {
      onAsk(item.question);
      return;
    }
    if (item.kind === 'tip') {
      setText(item.prefix);
      input.current?.focus();
      return;
    }
    onChosen();
    // The heading of the opened page takes focus, also when the destination is the page already shown.
    void navigate(item.target as Parameters<typeof navigate>[0]).then(() =>
      requestAnimationFrame(() => document.querySelector<HTMLElement>('#main h1')?.focus()),
    );
  };
  const keyDown = (event: KeyboardEvent) => {
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      setActive(Math.max(0, Math.min(items.length - 1, highlighted + (event.key === 'ArrowDown' ? 1 : -1))));
    } else if (event.key === 'Enter' && !event.nativeEvent.isComposing && event.keyCode !== 229) {
      event.preventDefault();
      if (!event.shiftKey) choose(items[highlighted]);
      else if (askedQuestion(text)) onAsk(askedQuestion(text));
    }
  };

  return (
    <>
      <div className="flex items-center gap-2 border-b px-3 [&_svg]:size-4 [&_svg]:shrink-0 [&_svg]:text-muted-foreground">
        <SearchIcon />
        <input
          ref={input}
          value={text}
          onChange={(event) => setText(event.target.value)}
          onKeyDown={keyDown}
          placeholder="Search or jump to…"
          aria-label="Search or jump to"
          role="combobox"
          aria-expanded="true"
          aria-controls={list}
          aria-autocomplete="list"
          autoComplete="off"
          spellCheck={false}
          aria-activedescendant={items.length ? `${list}-${highlighted}` : undefined}
          className="h-12 min-w-0 flex-1 bg-transparent text-base outline-none placeholder:text-muted-foreground"
        />
        {pending && <Loader2Icon className="animate-spin motion-reduce:animate-none" aria-hidden="true" />}
        <span role="status" className="sr-only">
          {pending ? 'Looking up…' : ''}
        </span>
        <span className="pointer-coarse:hidden">
          <Key>Esc</Key>
        </span>
      </div>
      <ul id={list} role="listbox" aria-label="Destinations" className="grid max-h-[min(24rem,60vh)] overflow-y-auto p-1 scrollbar-thin">
        {items.map((item, index) => {
          const Icon = icon(item);
          return (
            <li key={item.key} role="presentation">
              {(index === 0 || items[index - 1].group !== item.group) && (
                <p role="presentation" className="px-2 pt-2 pb-1 text-xs text-muted-foreground">
                  {item.group}
                </p>
              )}
              <div
                id={`${list}-${index}`}
                role="option"
                aria-selected={index === highlighted}
                onPointerMove={() => setActive(index)}
                onPointerDown={(event) => event.preventDefault()}
                onClick={() => choose(item)}
                className={cn(
                  'flex h-9 cursor-pointer items-center gap-2 rounded-md px-2 text-sm pointer-coarse:h-11 [&_svg]:size-4 [&_svg]:shrink-0 [&_svg:not([class*="text-"])]:text-muted-foreground',
                  index === highlighted && 'bg-accent',
                )}
              >
                <Icon />
                <span className="min-w-0 truncate">{item.label}</span>
                {item.detail && <span className="ml-auto shrink-0 text-xs text-muted-foreground">{item.detail}</span>}
              </div>
            </li>
          );
        })}
      </ul>
      {failed && (
        <p role="status" className="border-t px-3 py-2 text-sm text-muted-foreground">
          {lookAdvisories ? 'Advisories could not be looked up.' : 'Repositories and conversations could not be looked up.'}
        </p>
      )}
      <p className="flex flex-wrap items-center gap-x-4 gap-y-1 border-t px-3 py-2 text-xs text-muted-foreground pointer-coarse:hidden">
        <span>
          <Key>↑</Key> <Key>↓</Key> to navigate
        </span>
        <span>
          <Key>Enter</Key> to open
        </span>
        <span>
          <Key>Shift Enter</Key> to ask Corfedo
        </span>
      </p>
    </>
  );
}

function Key({ children }: { children: string }) {
  return <kbd className="rounded-xs border px-1 font-mono text-xs whitespace-pre text-muted-foreground">{children}</kbd>;
}
