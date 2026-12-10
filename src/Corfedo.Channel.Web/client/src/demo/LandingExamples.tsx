import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { Link, useRouteContext } from '@tanstack/react-router';
import type { BrowserConversationRun, BrowserConversationSummary } from '../api/generated';
import type { SecurityScope } from '../app/security';
import { recentQuery, threadQuery } from '../features/conversations/data/queries';
import { answerSources } from '../features/conversations/model';
import { useKeptQuestion } from './question';

/** Example conversations the landing shows. */
const shown = 3;

/** What the demo adds to the landing: the question kept across the sign-in for AI, in the composer, and the example conversations. */
export function DemoLanding() {
  useKeptQuestion();
  return <LandingExamples />;
}

/** Says what Corfedo is to a visitor who opens the demo without knowing it. */
export function LandingIntro() {
  return (
    <p className="max-w-xl text-center text-balance text-muted-foreground">
      Corfedo is self-hosted code search and AI answers across all your company’s repositories.
    </p>
  );
}

/**
 * The landing's example conversations from the example workspace, as cards that say what each answer holds: the question, the
 * repositories it cites, its sources, whether it draws a diagram and how long it took.
 */
export function LandingExamples() {
  const example = useRouteContext({ from: '__root__' }).security.example;
  const recent = useQuery({ ...recentQuery(example!), enabled: !!example }, example?.queries).data?.conversations.slice(0, shown) ?? [];
  if (!example || recent.length === 0) return null;
  return (
    <section aria-labelledby="landing-examples" className="grid gap-3 pt-4">
      <h2 id="landing-examples" className="text-center text-sm font-medium text-muted-foreground">
        See what answers look like
      </h2>
      <ul className="grid grid-cols-3 gap-3 max-sm:grid-cols-1">
        {recent.map((thread) => (
          <Card key={thread.conversationId} scope={example} thread={thread} />
        ))}
      </ul>
    </section>
  );
}

function Card({ scope, thread }: { scope: SecurityScope; thread: BrowserConversationSummary }) {
  const message = useInfiniteQuery(threadQuery(scope, thread.conversationId), scope.queries)
    .data?.pages.flatMap((page) => page.messages)
    .find((x) => x.ordinal === 1);
  const run = message?.runs.at(-1);
  return (
    <li className="grid">
      <Link
        to="/threads/$threadId"
        params={{ threadId: thread.conversationId }}
        className="grid content-between gap-3 rounded-xl border border-frame-border bg-composer p-3.5 text-sm transition-colors hover:border-foreground/25 focus-visible:outline-none focus-visible:accent-ring-2xl"
      >
        <span className="line-clamp-3 font-medium text-foreground">{message?.text ?? thread.title}</span>
        {run && <Facts run={run} />}
      </Link>
    </li>
  );
}

function Facts({ run }: { run: BrowserConversationRun }) {
  const sources = answerSources(run, new Map(run.evidence.map((item) => [item.key, item])));
  // The repositories the answer cites; those it only consulted are often searched and set aside.
  const repositories = [
    ...new Set(sources.cited.flatMap((item) => (item.evidence.repositoryName ? [item.evidence.repositoryName.split('/').at(-1)!] : []))),
  ];
  const seconds = run.completedAt ? Math.round((Date.parse(run.completedAt) - Date.parse(run.createdAt)) / 1000) : undefined;
  const facts = [
    `${sources.count} ${sources.count === 1 ? 'source' : 'sources'}`,
    run.answer?.includes('```mermaid') && 'diagram',
    seconds !== undefined && (seconds < 60 ? `${seconds} s` : `${Math.floor(seconds / 60)} min ${seconds % 60} s`),
  ].filter(Boolean);
  return (
    <span className="grid gap-0.5 text-xs text-muted-foreground">
      {repositories.length > 0 && (
        <span className="truncate">
          {repositories.slice(0, 3).join(' · ')}
          {repositories.length > 3 && ` +${repositories.length - 3}`}
        </span>
      )}
      <span className="tabular">{facts.join(' · ')}</span>
    </span>
  );
}
