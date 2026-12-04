import { memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { Link, useNavigate, useParams, useSearch } from '@tanstack/react-router';
import { useInfiniteQuery, useQuery, type InfiniteData } from '@tanstack/react-query';
import { ArrowDownIcon, EllipsisIcon, FilesIcon } from 'lucide-react';
import type { BrowserConversation, BrowserConversationMessage } from '../../../api/generated';
import { BrowserError } from '../../../api/http';
import { useSecurityScope } from '../../../app/context';
import { useHandoff, type SentHandoff } from '../../../app/handoff';
import { Failure, Loading } from '../../../components/Primitives';
import { ContextChip, sentReference, type ContextReference } from '../../../components/corfedo/Context';
import { useAskHandler } from '../../../components/corfedo/AskCorfedo';
import { PreviewHost, usePreview } from '../../../components/corfedo/PreviewHost';
import { ConversationSkeleton, useReveal } from '../../../components/corfedo/Skeletons';
import { ReferencePreview } from '../../references/ReferencePreview';
import { Composer, ComposerFrame, useComposer } from '../composer/Composer';
import { Pending } from '../composer/Pending';
import { cancelRun, conversationKeys, filesQuery, retryRun, threadQuery, usageQuery } from '../data/queries';
import { FilePreview } from '../files/FilePreview';
import { FilesView } from '../files/FilesView';
import {
  attempts,
  conversationBusy,
  limitMessage,
  otherSource,
  presentRun,
  profileUnavailable,
  reachedLimit,
  startedElsewhere,
  type CitedEvidence,
  type EvidenceLookup,
} from '../model';
import { Answer, SourcesPanel } from './Answer';
import { ConversationEvidence, PreviewState } from './Citations';
import { DeleteDialog, RenameDialog } from './ThreadDialogs';
import { threadContent, threadDock, threadFrame, threadScroller, ThreadShell } from './ThreadShell';
import { NearView, NearViewContext, useUnloading } from './unloading';
import { useRunWatch } from './useRunWatch';
import { fileOf, sourcesRunOf, sourcesToken } from '../url';
import { Button } from '@/components/ui/button';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';
import { cn } from '@/lib/utils';
import { NotFound } from '../../../components/corfedo/NotFound';

/** The space kept above a sent message scrolled to the top, and below the column's last item. */
const sentMessageMargin = 16,
  columnEndPadding = 24;
/** The preview panel never narrows the conversation below this width. */
const conversationMinWidth = 480;

/**
 * How a page shows its threads: `note` makes every thread read-only with that note in place of the composer, and `deletable` offers Delete.
 */
export type ThreadOptions = { note?: ReactNode; deletable?: boolean };

/**
 * A thread: its messages read backwards by page, the latest run followed live, and the composer.
 * A thread started in Slack, in Teams or through the API is read-only: it continues only where it started, so it has no composer, retry or rename,
 * and "Ask Corfedo" starts a new conversation.
 */
export function ThreadPage({ options = {} }: { options?: ThreadOptions }) {
  const { threadId } = useParams({ from: '/workspace/threads/$threadId' });
  const scope = useSecurityScope();
  const thread = useInfiniteQuery(threadQuery(scope, threadId));
  // A conversation just started from the landing shows its message in place while it loads, and appears without fading in.
  const handed = useHandoff('sent');
  const sent = handed?.conversationId === threadId ? handed : undefined;
  const reveal = useReveal(thread.isPending && !sent, threadId);
  if (thread.isPending) return sent ? <SentThread key={threadId} sent={sent} /> : <LoadingThread />;
  if (thread.error instanceof BrowserError && thread.error.status === 404)
    return (
      <NotFound title="Conversation not found" action={<Link to="/">New conversation</Link>}>
        It was deleted, or it belongs to someone else.
      </NotFound>
    );
  if (thread.isError)
    return (
      <div className="mx-auto grid w-full max-w-3xl gap-4 px-6 py-12">
        <Failure error={thread.error} retry={() => void thread.refetch()} />
      </div>
    );
  return (
    <Thread
      key={threadId}
      threadId={threadId}
      appear={!!reveal}
      data={thread.data}
      hasEarlier={thread.hasNextPage}
      loadingEarlier={thread.isFetchingNextPage}
      loadEarlier={() => thread.fetchNextPage()}
      refetch={() => thread.refetch()}
      options={options}
    />
  );
}

// The message the landing sent, acknowledged, while its thread loads. The run has started, so Stop shows, unavailable until the thread loads.
function SentThread({ sent }: { sent: SentHandoff }) {
  const composer = useComposer({ draftKey: sent.conversationId, conversationId: sent.conversationId, started: () => {} });
  return (
    <ThreadShell
      text={sent.text}
      references={sent.references}
      state="sent"
      composer={
        <Composer state={composer} placeholder="Ask a follow-up" autoFocus run={{ active: true, stopping: true, onStop: () => {} }} />
      }
    />
  );
}

// A thread while it loads: the conversation's shape and the composer's frame, which shows at once.
function LoadingThread() {
  return (
    <div data-page-fill className={threadFrame}>
      <div className={threadScroller}>
        <div className={threadContent}>
          <Loading skeleton={<ConversationSkeleton />}>Loading conversation…</Loading>
        </div>
        <div className={threadDock}>
          <ComposerFrame placeholder="Ask a follow-up" />
        </div>
      </div>
    </div>
  );
}

function Thread({
  threadId,
  appear,
  data,
  hasEarlier,
  loadingEarlier,
  loadEarlier,
  refetch,
  options: { deletable = true, ...options },
}: {
  threadId: string;
  appear: boolean;
  data: InfiniteData<BrowserConversation, unknown>;
  hasEarlier: boolean;
  loadingEarlier: boolean;
  loadEarlier: () => Promise<unknown>;
  refetch: () => Promise<unknown>;
  options: ThreadOptions;
}) {
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const search = useSearch({ from: '/workspace/threads/$threadId' });
  const usage = useQuery(usageQuery(scope));
  const conversation = data.pages[0].conversation;
  const note = options.note ?? (conversation.source !== 'Web' ? startedElsewhere[conversation.source] : undefined);
  const readOnly = note !== undefined;
  const messages = useMemo(() => [...data.pages].reverse().flatMap((page) => page.messages), [data.pages]);
  const runs = useMemo(() => messages.flatMap((message) => message.runs), [messages]);
  const latestMessage = messages.at(-1);
  const latestRun = latestMessage && attempts(latestMessage).latest;
  const files = useQuery(filesQuery(scope, threadId));
  const fileCount = files.data?.files.length ?? 0;
  const filesOpen = search.tab === 'files';
  const showFiles = (open: boolean) =>
    void navigate({ to: '.', search: (previous) => ({ ...previous, tab: open ? ('files' as const) : undefined }) });
  const refresh = useCallback(async () => {
    await refetch();
    void scope.queries.invalidateQueries({ queryKey: conversationKeys.files(scope, threadId) });
    void scope.queries.invalidateQueries({ queryKey: conversationKeys.lists(scope) });
    void scope.queries.invalidateQueries({ queryKey: conversationKeys.usage(scope) });
  }, [refetch, scope, threadId]);

  // The latest run is followed while it is in progress; a run that ended loads from the stored transcript.
  const followed = latestRun && latestRun.status !== 'terminal' ? latestRun.runId : undefined;
  const watch = useRunWatch(followed, () => void refresh());
  const [stop, setStop] = useState<{ runId: string; state: 'stopping' | 'failed' }>();
  const live = watch.view;
  const status = live?.status ?? latestRun?.status;
  const active = !!latestRun && status !== 'terminal';
  const stopping = active && (status === 'cancel_requested' || (stop?.runId === latestRun.runId && stop.state === 'stopping'));
  const requestStop = async () => {
    if (!latestRun) return;
    const runId = latestRun.runId;
    setStop({ runId, state: 'stopping' });
    try {
      const result = await cancelRun(scope, runId);
      if (result.outcome !== 'requested') await refresh();
    } catch {
      if (!scope.signal.aborted) setStop({ runId, state: 'failed' });
    }
  };
  const composer = useComposer({ draftKey: threadId, conversationId: threadId, defaultProfileId: latestRun?.profileId, started: refresh });
  const [retryFailed, setRetryFailed] = useState<string>();
  const retry = async () => {
    if (!latestRun) return;
    setRetryFailed(undefined);
    // Retry uses the profile chosen in the composer, as the next message would.
    const profileId = composer.profile.id;
    if (!profileId) {
      setRetryFailed('Choose a profile to retry.');
      return;
    }
    try {
      const result = await retryRun(scope, latestRun.runId, profileId);
      if (result.outcome === 'limit_exceeded' && result.limit) setRetryFailed(limitMessage(result.limit.scope, result.limit.resetsAt));
      if (result.outcome === 'other_source') setRetryFailed(otherSource);
      if (result.outcome === 'profile_unavailable') setRetryFailed(profileUnavailable('retry'));
      if (result.outcome === 'conversation_busy') setRetryFailed(conversationBusy);
      await refresh();
    } catch (error) {
      if (!scope.signal.aborted) setRetryFailed(error instanceof Error ? error.message : 'The answer could not be retried.');
    }
  };

  // "Ask Corfedo" adds the references and leaves focus in the composer, ready for the question; a read-only thread starts a new conversation.
  const { add } = composer;
  const askAbout = useCallback(
    (references: ContextReference[]) => {
      if (readOnly) void navigate({ to: '/', state: { ask: { references } } });
      else {
        references.forEach(add);
        document.getElementById('composer')?.focus();
      }
    },
    [add, navigate, readOnly],
  );
  useAskHandler(askAbout);
  const ask = useCallback((reference: ContextReference) => askAbout([reference]), [askAbout]);
  // The preview shows a citation, a source or an answer's Sources list; a Sources list of a run not loaded is not shown. Items opened from a
  // Sources list follow it, so Back returns to the list, which stays the answer's pressed Sources button.
  const listedRun = sourcesRunOf(search.preview);
  const preview = usePreview(listedRun && !runs.some((run) => run.runId === listedRun) ? undefined : search.preview);
  const { token: shown, origin, start } = preview;
  const previewState = useMemo(
    () => ({ preview: shown, sources: sourcesRunOf(origin), open: start, showSources: (runId: string) => start(sourcesToken(runId)) }),
    [shown, origin, start],
  );
  const streamed = live?.evidence;
  // The loaded runs' evidence is indexed when pages load; the live run's evidence is looked up first, so a tool result costs the same
  // in a thread of any length.
  const stored = useMemo(
    () =>
      new Map<string, CitedEvidence>(
        messages.flatMap((message) => message.runs.flatMap((run) => run.evidence.map((item) => [item.key, item] as const))),
      ),
    [messages],
  );
  const evidence = useMemo((): EvidenceLookup => ({ get: (key) => streamed?.[key] ?? stored.get(key) }), [stored, streamed]);
  const limit = reachedLimit(usage.data);
  const limitNote = limit ? limitMessage(limit.scope, limit.resetsAt) : undefined;
  const [renaming, setRenaming] = useState(false);
  const [deleting, setDeleting] = useState(false);
  useEffect(() => {
    document.title = [conversation.title, scope.tenant?.name, 'Corfedo'].filter(Boolean).join(' · ');
  }, [conversation.title, scope.tenant?.name]);

  // Reading position: new output is followed only while the reader is at the bottom. Scrolling only starts or stops following, so a reader
  // who scrolls near the end is not moved the rest of the way; the thread scrolls itself only when its content grows.
  const scroller = useRef<HTMLDivElement>(null);
  const [nearView] = useState(() => new NearView(() => scroller.current));
  useEffect(() => () => nearView.disconnect(), [nearView]);
  const [following, setFollowing] = useState(true);
  const followingNow = useRef(following);
  followingNow.current = following;
  const onScroll = () => {
    const element = scroller.current!;
    setFollowing(element.scrollHeight - element.scrollTop - element.clientHeight < 48);
  };
  const toBottom = useCallback(() => {
    const element = scroller.current;
    if (element) element.scrollTop = element.scrollHeight;
  }, []);
  // After a send, the latest exchange is at least as tall as the view above the composer: following it brings the sent
  // message to the top, and the answer grows into the space below instead of pushing the conversation up. A send resumes
  // following even when the reader had scrolled up.
  const composerBox = useRef<HTMLDivElement>(null);
  const [reserve, setReserve] = useState<number>();
  const sent = composer.sender.pending?.clientMessageId;
  useLayoutEffect(() => {
    if (!sent) return;
    setReserve(scroller.current!.clientHeight - composerBox.current!.offsetHeight - sentMessageMargin - columnEndPadding);
    // Set on the ref as well, so the growth of this send is followed in the same commit.
    followingNow.current = true;
    setFollowing(true);
  }, [sent]);
  const growth = `${messages.length}:${live ? Object.values(live.steps).join('').length : 0}:${live?.tools.length ?? 0}:${sent ?? ''}:${reserve ?? ''}`;
  useLayoutEffect(() => {
    if (followingNow.current) toBottom();
  }, [growth, toBottom]);
  // Content above the end also changes height after it renders (diagrams, highlighted code); a following reader stays at the end.
  const content = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const observer = new ResizeObserver(() => {
      if (followingNow.current) toBottom();
    });
    observer.observe(content.current!);
    return () => observer.disconnect();
  }, [toBottom]);
  // A link to a message or an answer (`#message-…`, `#run-…`) opens the thread there, loading earlier pages until it is found.
  const [anchor, setAnchor] = useState(() =>
    /^#(message|run)-[0-9a-f-]{36}$/i.test(window.location.hash) ? window.location.hash.slice(1) : undefined,
  );
  const earlier = useRef({ hasEarlier, loadingEarlier, loadEarlier });
  earlier.current = { hasEarlier, loadingEarlier, loadEarlier };
  useLayoutEffect(() => {
    if (!anchor) return;
    const element = document.getElementById(anchor);
    if (element) {
      const attempt = element.parentElement?.closest('details');
      if (attempt) attempt.open = true;
      element.scrollIntoView({ block: 'start' });
      setFollowing(false);
      setAnchor(undefined);
    } else if (!earlier.current.hasEarlier) setAnchor(undefined);
    // A page already loading is not restarted; the effect runs again when its messages arrive.
    else if (!earlier.current.loadingEarlier) void earlier.current.loadEarlier();
  }, [anchor, messages]);
  // "Show earlier messages" keeps the messages in view where they were.
  const showEarlier = async () => {
    const element = scroller.current!;
    const offset = element.scrollHeight - element.scrollTop;
    await loadEarlier();
    requestAnimationFrame(() => {
      element.scrollTop = element.scrollHeight - offset;
    });
  };

  const latestPresented = latestRun && presentRun(latestRun, live);
  const retryDisabled = latestPresented?.phase === 'limit' && !!limit;
  return (
    <PreviewState.Provider value={previewState}>
      <ConversationEvidence.Provider value={evidence}>
        <NearViewContext.Provider value={nearView}>
          <div data-page-fill className={threadFrame}>
            {/* The scrollbar's space is kept while the thread is shorter than the window, so text does not reflow when it grows taller. */}
            <div ref={scroller} onScroll={onScroll} className={threadScroller}>
              <h1 tabIndex={-1} className="sr-only">
                {conversation.title}
              </h1>
              {/* A zero-height sticky row keeps the thread menu in place without a bar covering the conversation. */}
              <div className="pointer-events-none sticky top-0 z-10 flex h-0 justify-end">
                <div className="pointer-events-auto mt-2 mr-2 flex gap-0.5 rounded-md bg-background">
                  {fileCount > 0 && (
                    <Button
                      variant="ghost"
                      size="sm"
                      className="text-muted-foreground"
                      aria-pressed={filesOpen}
                      onClick={() => showFiles(!filesOpen)}
                    >
                      <FilesIcon />
                      Files <span className="tabular">{fileCount}</span>
                    </Button>
                  )}
                  <DropdownMenu>
                    <DropdownMenuTrigger asChild>
                      <Button variant="ghost" size="icon-sm" aria-label="Conversation actions">
                        <EllipsisIcon />
                      </Button>
                    </DropdownMenuTrigger>
                    <DropdownMenuContent align="end">
                      {!readOnly && <DropdownMenuItem onSelect={() => setRenaming(true)}>Rename</DropdownMenuItem>}
                      <DropdownMenuItem
                        onSelect={() => void navigator.clipboard.writeText(`${window.location.origin}/threads/${threadId}`)}
                      >
                        Copy link
                      </DropdownMenuItem>
                      {deletable && (
                        <DropdownMenuItem variant="destructive" onSelect={() => setDeleting(true)}>
                          Delete
                        </DropdownMenuItem>
                      )}
                    </DropdownMenuContent>
                  </DropdownMenu>
                </div>
              </div>
              {/* The column's padding lies outside its 48 rem bound, so text gets the full width. */}
              {filesOpen && (
                <div className={threadContent}>
                  <FilesView conversationId={threadId} preview={shown} onOpen={start} onBack={() => showFiles(false)} />
                </div>
              )}
              <div ref={content} hidden={filesOpen} className={cn(threadContent, appear && 'animate-reveal')}>
                {hasEarlier && (
                  <Button
                    variant="ghost"
                    size="sm"
                    className="justify-self-center text-muted-foreground"
                    disabled={loadingEarlier}
                    onClick={() => void showEarlier()}
                  >
                    {loadingEarlier ? 'Loading earlier messages…' : 'Show earlier messages'}
                  </Button>
                )}
                {messages.map((message) => (
                  <Message
                    key={message.messageId}
                    conversationId={threadId}
                    message={message}
                    latest={message === latestMessage}
                    live={message === latestMessage ? live : undefined}
                    limitNote={limitNote}
                    onAsk={ask}
                    reserve={message === latestMessage && !composer.sender.pending ? reserve : undefined}
                    retry={
                      message === latestMessage && !active && !readOnly
                        ? { disabled: retryDisabled, onRetry: () => void retry() }
                        : undefined
                    }
                  />
                ))}
                {composer.sender.pending && (
                  <div style={{ minHeight: reserve }}>
                    <Pending pending={composer.sender.pending} onRetry={composer.sender.retry} />
                  </div>
                )}
                {watch.reconnecting && (
                  <p role="status" className="flex items-center gap-2 text-sm text-muted-foreground">
                    Reconnecting…
                    <Button variant="link" size="sm" className="h-auto p-0" onClick={watch.retryNow}>
                      Retry now
                    </Button>
                  </p>
                )}
                {watch.failure !== undefined && (
                  <p role="alert" className="text-sm text-destructive">
                    {watch.failure instanceof BrowserError && watch.failure.status !== 401
                      ? `The answer can no longer be followed: ${watch.failure.message}`
                      : 'The answer can no longer be followed.'}
                  </p>
                )}
                {stop?.state === 'failed' && stop.runId === latestRun?.runId && active && (
                  <p role="alert" className="flex items-center gap-2 text-sm text-destructive">
                    Could not stop the answer
                    <Button variant="link" size="sm" className="h-auto p-0" onClick={() => void requestStop()}>
                      Retry
                    </Button>
                  </p>
                )}
                {retryFailed && (
                  <p role="alert" className="text-sm text-destructive">
                    {retryFailed}
                  </p>
                )}
                {/* Under the last finished answer, scrolling with the thread rather than taking space above the composer. */}
                {latestRun?.answer && !active && !composer.sender.pending && (
                  <p className="text-center text-xs text-muted-foreground">AI-generated content. Check the cited sources.</p>
                )}
              </div>
              {/* The composer fades the conversation scrolling beneath it; Jump to latest floats above it. */}
              <div ref={composerBox} className={threadDock}>
                {!following && (
                  <Button
                    variant="outline"
                    size="sm"
                    onClick={() => {
                      toBottom();
                      setFollowing(true);
                    }}
                    className="absolute bottom-full left-1/2 z-10 mb-3 -translate-x-1/2 rounded-full bg-background shadow-sm
            hover:bg-background hover:bg-[image:linear-gradient(var(--accent),var(--accent))]"
                  >
                    <ArrowDownIcon />
                    Jump to latest
                  </Button>
                )}
                {readOnly ? (
                  <p className="rounded-xl border px-4 py-3 text-center text-sm text-muted-foreground">{note}</p>
                ) : (
                  <Composer
                    state={composer}
                    placeholder="Ask a follow-up"
                    autoFocus
                    defaults={
                      latestMessage && {
                        sources: {
                          mode: latestMessage.sources.mode,
                          repositories: latestMessage.sources.repositories,
                          contexts: latestMessage.sources.savedContexts,
                        },
                      }
                    }
                    run={{ active, stopping, onStop: () => void requestStop() }}
                  />
                )}
              </div>
            </div>
            <PreviewHost
              preview={preview}
              overlay={false}
              contentMinWidth={conversationMinWidth}
              render={(item, controls) => {
                const file = fileOf(item);
                if (file) return <FilePreview conversationId={threadId} file={file} onOpen={start} controls={controls} />;
                const runId = sourcesRunOf(item);
                if (!runId) return <ReferencePreview token={item} controls={controls} />;
                const listed = runs.find((run) => run.runId === runId);
                return listed ? <SourcesPanel run={listed} onOpen={preview.follow} onClose={controls.onClose} /> : null;
              }}
            />
            <RenameDialog open={renaming} onOpenChange={setRenaming} conversation={conversation} />
            <DeleteDialog open={deleting} onOpenChange={setDeleting} conversation={conversation} running={active} />
          </div>
        </NearViewContext.Provider>
      </ConversationEvidence.Provider>
    </PreviewState.Provider>
  );
}

/**
 * A user message as typed, with its context references, then its latest run; earlier attempts stay collapsed. `reserve` is
 * the least height of the latest exchange after a send. A message renders again only when its own props change, so streamed text and
 * typing in the composer do not render the earlier messages again. Far from the view, a message other than the latest keeps only its
 * height (`useUnloading`), so a long thread holds the content of the messages around the view.
 */
const Message = memo(function Message({
  conversationId,
  message,
  latest,
  live,
  limitNote,
  retry,
  onAsk,
  reserve,
}: {
  conversationId: string;
  message: BrowserConversationMessage;
  latest: boolean;
  live?: ReturnType<typeof useRunWatch>['view'];
  limitNote?: string;
  retry?: { disabled: boolean; onRetry: () => void };
  onAsk: Parameters<typeof Answer>[0]['onAsk'];
  reserve?: number;
}) {
  const { ref, held } = useUnloading<HTMLElement>(latest);
  const { latest: run, earlier } = attempts(message);
  const label = `message-${message.messageId}`;
  if (held !== undefined) return <section ref={ref} id={label} aria-label="Message" className="scroll-mt-4" style={{ height: held }} />;
  const answer = (shown: NonNullable<typeof run>, current: boolean) => (
    <Answer
      conversationId={conversationId}
      run={shown}
      live={current ? live : undefined}
      sources={message.sources}
      references={message.contextReferences}
      latest={current && latest}
      limitNote={limitNote}
      retry={current ? retry : undefined}
      onAsk={onAsk}
    />
  );
  return (
    <section ref={ref} id={label} aria-label="Message" className="grid scroll-mt-4 content-start gap-6" style={{ minHeight: reserve }}>
      <div className="ml-auto grid max-w-[85%] justify-items-end gap-1.5">
        {message.contextReferences.length > 0 && (
          <ul aria-label="Context" className="flex flex-wrap justify-end gap-1">
            {message.contextReferences.map((reference, index) => (
              <li key={index} className="flex">
                <ContextChip reference={sentReference(reference)} />
              </li>
            ))}
          </ul>
        )}
        {/* User messages show the text exactly as typed: no Markdown or HTML rendering, whitespace kept. */}
        <div
          data-context="text"
          data-message={message.messageId}
          className="rounded-xl bg-muted px-4 py-2.5 text-base leading-7 wrap-break-word whitespace-pre-wrap"
        >
          {message.text}
        </div>
      </div>
      {earlier.length > 0 && (
        <details className="text-sm text-muted-foreground">
          <summary className="cursor-pointer">{earlier.length === 1 ? 'Previous attempt' : `${earlier.length} previous attempts`}</summary>
          <div className="mt-3 grid gap-6 border-l pl-4">
            {earlier.map((item) => (
              <div key={item.runId} id={`run-${item.runId}`}>
                {answer(item, false)}
              </div>
            ))}
          </div>
        </details>
      )}
      {run && <div id={`run-${run.runId}`}>{answer(run, true)}</div>}
    </section>
  );
});
