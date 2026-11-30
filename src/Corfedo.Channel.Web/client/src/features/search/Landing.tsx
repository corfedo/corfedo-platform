import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useSecurityScope } from '../../app/context';
import { browserMostUsedPackage, browserSecurityAdvisories } from '../../api/generated';
import { responseData } from '../../api/http';
import { tenantQuery } from '../access/queries';
import { directoryQuery, summaryQuery } from '../repositories/data/queries';
import { reach } from '../repositories/model';
import { Highlighted } from './query/Highlighted';
import { SyntaxTips } from './query/SyntaxHelp';
import { CoverageButton } from './results/Toolbar';

/** A landing example: a query and what it finds. */
export type SearchExample = { title: string; query: string };

/** A syntax sample: its text, the stand-in for a value that only the workspace has, and what it matches or narrows to. */
type Sample = { text: string; value?: string; meaning: string };
const groups: { title: string; samples: Sample[] }[] = [
  {
    title: 'Match',
    samples: [
      { text: 'retry policy', meaning: 'Words' },
      { text: '"exact phrase"', meaning: 'Phrase' },
      { text: '/retry_\\w+/', meaning: 'Pattern' },
      { text: 'a OR b', meaning: 'Either' },
    ],
  },
  {
    title: 'In files',
    samples: [
      { text: 'lang:rust', meaning: 'Language' },
      { text: 'file:^src/', meaning: 'Path' },
      { text: '-file:tests', meaning: 'Exclude' },
      { text: 'sym:Name', meaning: 'Symbol name' },
    ],
  },
  {
    title: 'In repositories',
    samples: [
      { text: 'repo:', value: 'name', meaning: 'Repository' },
      { text: 'org:', value: 'owner', meaning: 'Owner' },
      { text: 'depends_on:', value: 'package', meaning: 'Uses a package' },
      { text: 'affected_by:', value: 'advisory', meaning: 'Affected by an advisory' },
    ],
  },
];

/** What a sample puts in the field: a filter's name, whose values the query menu then offers from the workspace, or the sample itself. */
export const sampleInsertion = (text: string) => (text.includes(':') ? text.slice(0, text.indexOf(':') + 1) : text);

/**
 * The examples from the workspace: the first uses the package the most permitted repositories
 * declare, and the advisory example the newest advisory with an open finding. An example without data is left out, so a name
 * that is not in the workspace is never shown.
 */
function useWorkspaceExamples(enabled: boolean): SearchExample[] | undefined {
  const scope = useSecurityScope();
  const pkg = useQuery({
    queryKey: [...scope.key, 'search', 'landing', 'package'] as const,
    staleTime: 5 * 60_000,
    retry: false,
    enabled,
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserMostUsedPackage({ client: scope.client, signal })), signal),
  });
  const advisory = useQuery({
    queryKey: [...scope.key, 'search', 'landing', 'advisory'] as const,
    staleTime: 5 * 60_000,
    retry: false,
    enabled,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserSecurityAdvisories({ client: scope.client, signal, query: { affected: true, limit: 1 } })),
        signal,
      ),
  });
  if (!enabled || pkg.isPending || advisory.isPending) return undefined;
  const used = pkg.data?.package;
  const affecting = advisory.data?.advisories[0]?.advisory.advisoryId;
  return [
    { title: 'Find retry handling', query: ['retry', used && `depends_on:${used.insertion}`, '-file:tests'].filter(Boolean).join(' ') },
    ...(affecting ? [{ title: 'Search repositories affected by an advisory', query: `affected_by:${affecting}` }] : []),
  ];
}

/**
 * The page before a query: under the logo and the query field, the reach line while some
 * repositories are not searchable, and the syntax sheet. A filter sample puts the filter's name in the field, a match sample itself and
 * an example its query, none of them submitting.
 */
export function Landing({
  examples,
  onExample,
  onInsert,
}: {
  examples?: SearchExample[];
  onExample: (query: string) => void;
  onInsert: (text: string) => void;
}) {
  const workspace = useWorkspaceExamples(!examples);
  const [tips, setTips] = useState(false);
  return (
    <div className="mx-auto grid w-full max-w-3xl gap-6">
      <Reach />
      <SyntaxSheet examples={examples ?? workspace} onExample={onExample} onInsert={onInsert} onTips={() => setTips(true)} />
      <SyntaxTips open={tips} onOpenChange={setTips} onInsert={onInsert} />
    </div>
  );
}

const rowClass =
  '-mx-1.5 flex min-h-8 w-[calc(100%+0.75rem)] items-center gap-3 rounded-md px-1.5 text-left hover:bg-accent pointer-coarse:min-h-10';
const sampleClass = 'rounded-sm bg-muted px-1.5 py-0.5 font-mono text-code';

/** The syntax samples as three groups side by side, then the examples, loading while `examples` is undefined, and All filters. */
export function SyntaxSheet({
  examples,
  onExample,
  onInsert,
  onTips,
}: {
  examples?: SearchExample[];
  onExample: (query: string) => void;
  onInsert: (text: string) => void;
  onTips: () => void;
}) {
  const group = ({ title, samples }: (typeof groups)[number]) => (
    <section key={title} aria-label={title} className="grid content-start gap-1">
      <h2 className="pb-1 text-xs font-medium text-muted-foreground">{title}</h2>
      <ul className="grid">
        {samples.map((sample) => (
          <li key={sample.text}>
            <button
              type="button"
              className={rowClass}
              onClick={() => onInsert(sampleInsertion(sample.text))}
              aria-label={`Put ${sampleInsertion(sample.text)} in the search field`}
            >
              <code className={sampleClass}>
                <Highlighted text={sample.text} />
                {sample.value && <span className="text-muted-foreground">{sample.value}</span>}
              </code>
              <span className="text-sm whitespace-nowrap text-muted-foreground">{sample.meaning}</span>
            </button>
          </li>
        ))}
      </ul>
    </section>
  );
  return (
    <div className="grid gap-7">
      <div className="flex flex-wrap justify-between gap-x-8 gap-y-7">{groups.map(group)}</div>
      {examples?.length !== 0 && (
        <section aria-label="Examples" className="grid content-start justify-items-start gap-1">
          <h2 className="pb-1 text-xs font-medium text-muted-foreground">Examples</h2>
          {!examples ? (
            <div aria-hidden="true" className="grid gap-2 py-1">
              <div className="h-6 w-96 max-w-full animate-pulse rounded-sm bg-muted motion-reduce:animate-none" />
              <div className="h-6 w-72 max-w-full animate-pulse rounded-sm bg-muted motion-reduce:animate-none" />
            </div>
          ) : (
            <ul className="grid">
              {examples.map((example) => (
                <li key={example.query}>
                  <button
                    type="button"
                    className={`${rowClass} flex-wrap gap-y-1 py-1`}
                    onClick={() => onExample(example.query)}
                    aria-label={`Use query: ${example.title}`}
                  >
                    <code className={`${sampleClass} [overflow-wrap:anywhere]`}>
                      <Highlighted text={example.query} />
                    </code>
                    <span className="text-sm text-muted-foreground">{example.title}</span>
                  </button>
                </li>
              ))}
            </ul>
          )}
        </section>
      )}
      <button type="button" className="w-fit text-sm font-medium link" onClick={onTips}>
        All filters
      </button>
    </div>
  );
}

/** "15 of 19 repositories searchable" and the not-indexed coverage item naming them, with Index them for people who can index. Nothing while every repository is searchable. */
function Reach() {
  const scope = useSecurityScope();
  const summary = useQuery(summaryQuery(scope));
  const indexer = useQuery(tenantQuery(scope)).data?.repositoryPermissions.includes('IndexingWrite') ?? false;
  const counts = summary.data && reach(summary.data);
  const unindexed = useQuery({ ...directoryQuery(scope, { status: 'NotIndexed' }), enabled: !!counts?.notIndexed });
  if (!counts) return null;
  if (counts.total === 0) return <p className="text-sm text-muted-foreground">No repositories to search yet.</p>;
  if (counts.searchable === counts.total) return null;
  const names = unindexed.data?.repositories.map((repository) => repository.name) ?? [];
  return (
    <p className="flex flex-wrap items-center gap-x-2 text-sm text-muted-foreground tabular">
      <span>
        {counts.searchable.toLocaleString('en-US')} of {counts.total.toLocaleString('en-US')}{' '}
        {counts.total === 1 ? 'repository' : 'repositories'} searchable
      </span>
      {counts.notIndexed > 0 && (
        <>
          <span aria-hidden="true">·</span>
          <CoverageButton
            indexer={indexer}
            item={{
              kind: 'notIndexed',
              count: counts.notIndexed,
              names: names.slice(0, 20),
              repositoryIds: unindexed.data?.repositories.slice(0, 20).map((repository) => repository.repositoryId) ?? [],
            }}
          />
        </>
      )}
    </p>
  );
}
