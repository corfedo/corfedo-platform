import {
  useEffect,
  useId,
  useLayoutEffect,
  useRef,
  useState,
  type ClipboardEvent,
  type DragEvent,
  type KeyboardEvent,
  type ReactElement,
} from 'react';
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { ArrowUpIcon, CheckIcon, ChevronDownIcon, DatabaseIcon, LoaderCircleIcon, SquareIcon } from 'lucide-react';
import type { BrowserAgentRunStarted, BrowserAiProfile } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { useConnection } from '../../../app/connectivity';
import { ContextChip, type ContextReference } from '../../../components/corfedo/Context';
import { tenantQuery } from '../../access/queries';
import { toolLabel } from '../../ai/tools';
import { aiAvailability, selectedProfile, type AiAvailability } from '../../aiSettings/model';
import { providersQuery } from '../../aiSettings/queries';
import { profilesQuery, repositoriesQuery, usageQuery } from '../data/queries';
import { largePaste, limitMessage, reachedLimit, sendBlock, sourceRows, type SourceRow } from '../model';
import { ownerLabels } from '../../contexts/model';
import { contextsQuery } from '../../contexts/queries';
import { caretPoint } from './caret';
import { AddContext, linkReference, MentionList, useMentionChoice, useMentionItems, type PickerRepository } from './ContextPicker';
import { useDraft, type Draft } from './draft';
import { mentionAt, parseForgeLink, removeMention, withoutPasted, type Mention } from './mentions';
import { useSender, type SendRequest, type SourceSelection } from './send';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuLabel,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { Input } from '@/components/ui/input';
import { Popover, PopoverAnchor, PopoverContent, PopoverTrigger } from '@/components/ui/popover';
import { Textarea } from '@/components/ui/textarea';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';

const allSources: SourceSelection = { mode: 'all', repositories: [], contexts: [] };
const sameSources = (a: SourceSelection, b: SourceSelection) =>
  a.mode === b.mode &&
  a.repositories.length === b.repositories.length &&
  a.repositories.every((item) => b.repositories.some((other) => other.repositoryId === item.repositoryId)) &&
  a.contexts.length === b.contexts.length &&
  a.contexts.every((item) => b.contexts.some((other) => other.contextId === item.contextId));

/**
 * The composer of the landing (no conversation) or of a thread: its draft for the tab's lifetime, the profile chosen for the next message
 * (`defaultProfileId` until one is chosen; a thread's Retry uses it too), the message being sent and the send itself. `started` runs after
 * the backend acknowledges a send.
 */
export function useComposer({
  draftKey,
  conversationId,
  defaultProfileId,
  started,
}: {
  draftKey: string;
  conversationId?: string;
  defaultProfileId?: string;
  started: (response: BrowserAgentRunStarted, request: SendRequest) => Promise<void> | void;
}) {
  const scope = useSecurityScope();
  const draft = useDraft(draftKey);
  const sender = useSender(scope, conversationId, draft.restore, started);
  const profiles = useQuery(profilesQuery(scope));
  const [chosen, choose] = useState<string>();
  const available = profiles.data?.profiles ?? [];
  const id = selectedProfile(available, chosen ?? defaultProfileId);
  const profile = {
    id,
    entry: available.find((item) => item.profileId === id),
    available,
    loading: profiles.isPending,
    data: profiles.data,
    choose,
  };
  return { ...draft, sender, profile };
}
export type ComposerState = ReturnType<typeof useComposer>;

/**
 * The composer: context chips, the text, the Add context, Sources and Profile
 * controls and Send, or Stop while a run is active. Enter sends and Shift+Enter starts a new line, never during IME composition. A typed
 * `@` opens the context picker at the caret, where Enter chooses instead; a pasted forge link of a readable repository becomes a chip.
 * Its message line reports limits, blocked sends, refusals and pasted content it does not accept.
 */
export function Composer({
  state,
  placeholder,
  defaults,
  run,
  autoFocus,
}: {
  state: ComposerState;
  placeholder: string;
  autoFocus?: boolean;
  /** The sources of the thread's latest message, which the next message starts with. */
  defaults?: { sources?: SourceSelection };
  /** The thread's active run: Stop replaces Send and the profile cannot change. */
  run?: { active: boolean; stopping: boolean; onStop: () => void };
}) {
  const scope = useSecurityScope();
  const client = useQueryClient();
  const usage = useQuery(usageQuery(scope));
  const { draft, setText, editText, add, remove, sender } = state;
  const { id: profileId, entry: profile, available, loading: profilesLoading, choose } = state.profile;
  const [sources, setSources] = useState<SourceSelection>(defaults?.sources ?? allSources);
  const [notice, setNotice] = useState<string>();
  const text = useRef<HTMLTextAreaElement>(null);
  useEffect(() => {
    if (autoFocus) text.current?.focus();
  }, [autoFocus]);

  // The repositories chosen as context or as sources, where the picker also finds files and symbols.
  const selected: PickerRepository[] = [
    ...draft.references.flatMap((reference) =>
      reference.target.kind === 'repository' && reference.target.repositoryId
        ? [{ repositoryId: reference.target.repositoryId, name: reference.title }]
        : [],
    ),
    ...(sources.mode === 'only'
      ? sources.repositories.flatMap((item) => (item.name ? [{ repositoryId: item.repositoryId, name: item.name }] : []))
      : []),
  ].filter((item, index, all) => all.findIndex((other) => other.repositoryId === item.repositoryId) === index);
  const [mention, setMention] = useState<Mention>();
  // The `@` whose picker Escape closed; it stays closed until another `@` is typed.
  const [dismissed, setDismissed] = useState<number>();
  const picking = !!mention && mention.start !== dismissed;
  const list = useId();
  const mentionItems = useMentionItems(picking, mention?.query ?? '', selected);
  // Where the caret goes once the text without a picked mention is rendered, before any further typing.
  const caretAfter = useRef<number>(undefined);
  useLayoutEffect(() => {
    if (caretAfter.current === undefined) return;
    text.current?.setSelectionRange(caretAfter.current, caretAfter.current);
    caretAfter.current = undefined;
  }, [draft.text]);
  const pick = (reference: ContextReference) => {
    if (mention) {
      const next = removeMention(draft.text, mention);
      caretAfter.current = next.caret;
      setText(next.text);
    }
    add(reference);
    setMention(undefined);
    text.current?.focus();
  };
  const choice = useMentionChoice(mentionItems.items, pick, () => setDismissed(mention?.start), `${mention?.start}:${mention?.query}`);
  const follow = (area: HTMLTextAreaElement) => {
    const found = area.selectionStart === area.selectionEnd ? mentionAt(area.value, area.selectionStart) : undefined;
    setMention((current) => (current?.start === found?.start && current?.query === found?.query ? current : found));
    if (found?.start !== dismissed) setDismissed(undefined);
  };
  const anchor = picking && text.current ? caretPoint(text.current, mention.start) : undefined;

  const unavailable: AiAvailability | undefined = state.profile.data ? aiAvailability(available) : undefined;
  // Without a profile, a registered AI entry lets the actor write and offers its way to AI when they send.
  const gated = unavailable === 'none' && !!AiEntryView;
  const offline = !gated && (unavailable === 'none' || unavailable === 'unusable');
  const [gate, setGate] = useState(false);
  const limit = reachedLimit(usage.data);
  const block = gated
    ? undefined
    : profilesLoading
      ? 'Loading profiles…'
      : sendBlock({ text: draft.text, sources, profile: { chosen: profileId, available: !!profile, usable: profile?.usable } });
  const active = run?.active ?? false;
  const sending = sender.pending?.state === 'sending';
  // Without a connection the message is not sent later on its own: it stays in the composer until the person sends it.
  const disconnected = useConnection().state !== 'online';
  const message = limit
    ? limitMessage(limit.scope, limit.resetsAt)
    : (sender.notice ??
      notice ??
      (disconnected && draft.text.trim() ? 'You can send once the connection returns. Your message stays here.' : undefined) ??
      (draft.text.trim() ? block : undefined) ??
      (defaults?.sources && !sameSources(defaults.sources, sources) ? 'Earlier messages may still refer to other sources.' : undefined));
  const canSend = !active && !sending && !limit && !block && !offline && !disconnected && draft.text.trim().length > 0;

  const send = () => {
    if (canSend && gated) return setGate(true);
    if (!canSend || !profileId) return;
    setNotice(undefined);
    void sender.send({ text: draft.text, references: draft.references, profileId, sources });
    state.replace({ text: '', references: [] });
  };
  const keyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    if (picking && (event.key !== 'Enter' || choice.shown.length > 0) && choice.keyDown(event)) return;
    if (event.key !== 'Enter' || event.shiftKey || event.nativeEvent.isComposing || event.keyCode === 229) return;
    event.preventDefault();
    send();
  };
  const paste = (event: ClipboardEvent<HTMLTextAreaElement>) => {
    if (event.clipboardData.files.length > 0) {
      event.preventDefault();
      setNotice('Attachments are not supported yet.');
      return;
    }
    const pasted = event.clipboardData.getData('text/plain');
    setNotice(
      pasted.length > largePaste
        ? `The pasted text has ${pasted.length.toLocaleString('en-US')} characters. It stays in the message as plain text.`
        : undefined,
    );
    // The link is pasted as text and replaced by its chip once it resolves to a readable repository; otherwise it stays text.
    const link = parseForgeLink(pasted);
    if (link)
      void linkReference(client, scope, link).then(
        (reference) => {
          if (!reference) return;
          add(reference);
          editText((current) => withoutPasted(current, pasted));
        },
        () => undefined,
      );
  };
  const drop = (event: DragEvent<HTMLFormElement>) => {
    if (!event.dataTransfer.types.includes('Files')) return;
    event.preventDefault();
    setNotice('Attachments are not supported yet.');
  };

  return (
    <div className="grid gap-3">
      <form
        onSubmit={(event) => {
          event.preventDefault();
          send();
        }}
        onDragOver={(event) => {
          if (event.dataTransfer.types.includes('Files')) event.preventDefault();
        }}
        onDrop={drop}
        className={cn(frame, 'has-[textarea:focus-visible]:accent-ring-2xl')}
      >
        {draft.references.length > 0 && (
          <ul aria-label="Context" className="flex flex-wrap gap-1 px-1 pt-0.5 pb-1">
            {draft.references.map((reference) => (
              <li key={reference.source}>
                <ContextChip reference={reference} onRemove={() => remove(reference)} />
              </li>
            ))}
          </ul>
        )}
        <label htmlFor="composer" className="sr-only">
          Message
        </label>
        <Popover
          open={picking}
          onOpenChange={(open) => {
            if (!open) setDismissed(mention?.start);
          }}
        >
          {anchor && text.current && (
            <PopoverAnchor asChild>
              <span
                aria-hidden="true"
                className="pointer-events-none absolute w-px"
                style={{ left: text.current.offsetLeft + anchor.left, top: text.current.offsetTop + anchor.top, height: anchor.height }}
              />
            </PopoverAnchor>
          )}
          <PopoverContent
            side="top"
            align="start"
            className="w-96 max-w-[calc(100vw-2rem)] p-1"
            onOpenAutoFocus={(event) => event.preventDefault()}
            onCloseAutoFocus={(event) => event.preventDefault()}
            onInteractOutside={(event) => {
              if (event.target === text.current) event.preventDefault();
            }}
          >
            <MentionList id={list} choice={choice} pending={mentionItems.pending} failed={mentionItems.failed} />
          </PopoverContent>
        </Popover>
        <Textarea
          ref={text}
          id="composer"
          data-primary-input
          value={draft.text}
          disabled={offline}
          onChange={(event) => {
            setText(event.target.value);
            sender.clearNotice();
            follow(event.target);
          }}
          onSelect={(event) => follow(event.currentTarget)}
          onKeyDown={keyDown}
          onPaste={paste}
          placeholder={placeholder}
          rows={2}
          aria-autocomplete="list"
          aria-controls={picking ? list : undefined}
          aria-activedescendant={picking && choice.shown.length ? `${list}-${choice.active}` : undefined}
          className={field}
        />
        {!offline && message && (
          <p role="status" className="px-2 pb-1 text-sm text-muted-foreground">
            {message}
          </p>
        )}
        <div className="flex items-center gap-0.5">
          <AddContext
            selected={selected}
            onPick={(reference) => {
              add(reference);
              text.current?.focus();
            }}
          />
          <SourcesMenu value={sources} onChange={setSources} />
          <ProfileMenu
            profiles={available}
            loading={profilesLoading}
            value={profileId}
            unavailable={!!profileId && !profilesLoading && !profile}
            disabled={active}
            onChange={choose}
          />
          {active ? (
            <Button
              type="button"
              size="icon"
              aria-label={run?.stopping ? 'Stopping' : 'Stop'}
              disabled={run?.stopping}
              onClick={run?.onStop}
              className="rounded-lg"
            >
              {run?.stopping ? (
                <LoaderCircleIcon className="animate-spin motion-reduce:animate-none" />
              ) : (
                <SquareIcon className="fill-current" />
              )}
            </Button>
          ) : (
            <Popover open={gate && gated} onOpenChange={setGate}>
              <PopoverAnchor asChild>
                <Button type="submit" size="icon" disabled={!canSend} aria-label={sending ? 'Sending' : 'Send'} className="rounded-lg">
                  <ArrowUpIcon />
                </Button>
              </PopoverAnchor>
              {AiEntryView && (
                <PopoverContent side="top" align="end" className="w-80 max-w-[calc(100vw-2rem)]">
                  <AiEntryView draft={draft} />
                </PopoverContent>
              )}
            </Popover>
          )}
        </div>
      </form>
      {offline && <AiUnavailable state={unavailable} />}
    </div>
  );
}

const frame = 'relative rounded-2xl border border-composer-border bg-composer p-2 shadow-composer';
const field =
  'max-h-[40dvh] min-h-12 resize-none border-0 bg-transparent px-2 py-1 text-base shadow-none field-sizing-content focus-visible:outline-none';

/** The composer's frame while its thread loads: the composer's size and place, not usable until the thread loads. */
export function ComposerFrame({ placeholder }: { placeholder: string }) {
  return (
    <div className={frame}>
      <Textarea aria-label="Message" disabled placeholder={placeholder} rows={2} className={field} />
      <div className="flex items-center justify-end">
        <Button type="button" size="icon" disabled aria-label="Send" className="rounded-lg">
          <ArrowUpIcon />
        </Button>
      </div>
    </div>
  );
}

/**
 * What the composer offers when no profile is available to the actor and they send `draft`; a build may register one. With it the
 * composer accepts a message instead of saying that AI is not configured.
 */
export type AiEntry = (props: { draft: Draft }) => ReactElement;
let AiEntryView: AiEntry | undefined;
export function registerAiEntry(next: AiEntry) {
  AiEntryView = next;
}

/**
 * Why the composer is disabled: no profile is available to the actor, or none can answer right now. Administrators get a link to the AI
 * settings that fix it; others are asked to contact one.
 */
function AiUnavailable({ state }: { state: 'none' | 'unusable' }) {
  const scope = useSecurityScope();
  const manages = useQuery(tenantQuery(scope)).data?.permissions.includes('AiManage') ?? false;
  const providers = useQuery({ ...providersQuery(scope), enabled: manages });
  const to = state === 'none' && providers.data?.providers.length ? '/settings/ai/profiles' : '/settings/ai/providers';
  return (
    <p role="status" className="px-4 text-sm text-muted-foreground">
      {state === 'none' ? 'AI is not configured for this workspace.' : 'AI is not available right now.'}{' '}
      {manages ? (
        <Link to={to} className="link">
          {state === 'none' ? 'Configure AI' : 'Check providers'}
        </Link>
      ) : (
        'Ask a workspace administrator to set it up.'
      )}
    </p>
  );
}

/** The profile choice; it stays hidden while the profiles load, so no placeholder name shows first. */
function ProfileMenu({
  profiles,
  loading,
  value,
  unavailable,
  disabled,
  onChange,
}: {
  profiles: BrowserAiProfile[];
  loading: boolean;
  value?: string;
  unavailable: boolean;
  disabled: boolean;
  onChange: (profileId: string) => void;
}) {
  const current = profiles.find((profile) => profile.profileId === value);
  return (
    <DropdownMenu>
      <Tooltip>
        <TooltipTrigger asChild>
          <span
            className={cn(
              'mr-1 ml-auto inline-flex',
              loading ? 'invisible' : 'animate-in fade-in-0 duration-200 motion-reduce:animate-none',
            )}
          >
            <DropdownMenuTrigger asChild>
              <Button
                type="button"
                variant="ghost"
                size="sm"
                disabled={disabled || profiles.length === 0}
                className={cn('text-muted-foreground', unavailable && 'text-destructive')}
              >
                {unavailable ? 'Profile unavailable' : (current?.name ?? 'Profile')}
                <ChevronDownIcon />
              </Button>
            </DropdownMenuTrigger>
          </span>
        </TooltipTrigger>
        <TooltipContent>{disabled ? 'The profile can change when the answer ends' : 'Profile'}</TooltipContent>
      </Tooltip>
      <DropdownMenuContent align="end" className="w-80">
        <DropdownMenuLabel className="text-xs text-muted-foreground">Profile for the next message</DropdownMenuLabel>
        <DropdownMenuRadioGroup value={value} onValueChange={onChange}>
          {profiles.map((profile) => (
            <DropdownMenuRadioItem key={profile.profileId} value={profile.profileId} className="items-start">
              <span className="grid gap-0.5">
                <span className="font-medium">{profile.name}</span>
                {profile.description && <span className="text-xs text-muted-foreground">{profile.description}</span>}
                {!profile.usable && <span className="text-xs text-warning">Not available right now</span>}
                <span className="text-xs text-muted-foreground">
                  {profile.model}
                  {profile.tools.length > 0 && ` · ${profile.tools.map(toolLabel).join(', ')}`}
                </span>
              </span>
            </DropdownMenuRadioItem>
          ))}
        </DropdownMenuRadioGroup>
        {profiles.length === 0 && (
          <>
            <DropdownMenuSeparator />
            <p className="px-2 py-1.5 text-sm text-muted-foreground">No profile is available to you.</p>
          </>
        )}
      </DropdownMenuContent>
    </DropdownMenu>
  );
}

/** Repositories matching a filter, for the Sources menu. */
function useRepositories(q: string, enabled: boolean) {
  const scope = useSecurityScope();
  return useQuery({ ...repositoriesQuery(scope, q.trim()), enabled, placeholderData: keepPreviousData });
}

/** All my sources, or Only selected with the saved contexts (the caller's, then the workspace's) before the repositories. */
function SourcesMenu({ value, onChange }: { value: SourceSelection; onChange: (value: SourceSelection) => void }) {
  const scope = useSecurityScope();
  const [open, setOpen] = useState(false);
  const [q, setQ] = useState('');
  const listing = open && value.mode === 'only';
  const repositories = useRepositories(q, listing);
  const contexts = useQuery({ ...contextsQuery(scope), enabled: listing });
  const selected = (row: SourceRow) =>
    row.kind === 'context'
      ? value.contexts.some((item) => item.contextId === row.id)
      : value.repositories.some((item) => item.repositoryId === row.id);
  const toggle = (row: SourceRow) =>
    onChange(
      row.kind === 'context'
        ? {
            ...value,
            mode: 'only',
            contexts: selected(row)
              ? value.contexts.filter((item) => item.contextId !== row.id)
              : [...value.contexts, { contextId: row.id, name: row.name }],
          }
        : {
            ...value,
            mode: 'only',
            repositories: selected(row)
              ? value.repositories.filter((item) => item.repositoryId !== row.id)
              : [...value.repositories, { repositoryId: row.id, name: row.name }],
          },
    );
  const results = repositories.data?.repositories ?? [];
  const rows = sourceRows(value, contexts.data?.contexts ?? [], results, q);
  const label = value.mode === 'all' ? 'All' : `Only ${value.repositories.length + value.contexts.length}`;
  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger asChild>
        <Button type="button" variant="ghost" size="sm" className="text-muted-foreground">
          <DatabaseIcon />
          Sources: {label}
          <ChevronDownIcon />
        </Button>
      </PopoverTrigger>
      <PopoverContent align="start" className="grid w-80 gap-1 p-1">
        {(['all', 'only'] as const).map((mode) => (
          <button
            key={mode}
            type="button"
            onClick={() => onChange(mode === 'all' ? allSources : { ...value, mode })}
            className="flex h-8 items-center gap-2 rounded-md px-2 text-left text-sm hover:bg-accent"
            aria-pressed={value.mode === mode}
          >
            <CheckIcon className={cn('size-4', value.mode !== mode && 'invisible')} aria-hidden="true" />
            {mode === 'all' ? 'All my sources' : 'Only selected'}
          </button>
        ))}
        {value.mode === 'only' && (
          <div className="grid gap-1 border-t pt-1">
            <Input
              value={q}
              onChange={(event) => setQ(event.target.value)}
              placeholder="Find contexts and repositories"
              aria-label="Find sources"
              className="h-8"
            />
            {/* A fixed-height list whose rows keep their place when checked, so the menu does not resize or move while choosing. Selected
            sources outside the current results come first in their part. */}
            <ul aria-label="Sources" className="grid h-60 content-start overflow-y-auto scrollbar-thin">
              {rows.map((row) => (
                <li key={`${row.kind}:${row.id}`}>
                  <label className="flex h-8 items-center gap-2 rounded-md px-2 text-sm hover:bg-accent">
                    <Checkbox checked={selected(row)} onCheckedChange={() => toggle(row)} />
                    <span className={cn('min-w-0 flex-1 truncate', row.kind === 'repository' && 'font-mono text-xs')}>
                      {row.name ?? (row.kind === 'context' ? 'Saved context' : row.id)}
                    </span>
                    {!row.name ? (
                      <span className="text-xs text-destructive">No access</span>
                    ) : (
                      row.owner && <span className="text-xs text-muted-foreground">{ownerLabels[row.owner]}</span>
                    )}
                  </label>
                </li>
              ))}
            </ul>
            {(repositories.isError || contexts.isError) && (
              <p className="px-2 py-1 text-sm text-muted-foreground">Sources could not be loaded.</p>
            )}
          </div>
        )}
      </PopoverContent>
    </Popover>
  );
}
