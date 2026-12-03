import { useEffect, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useNavigate, useParams } from '@tanstack/react-router';
import { BookOpenIcon, CircleDashedIcon, LockIcon } from 'lucide-react';
import type { BrowserRepository } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Status } from '../../../components/Primitives';
import { SearchInput } from '../../../components/corfedo/SearchInput';
import { useReveal } from '../../../components/corfedo/Skeletons';
import { Markdown, documentHeadings } from '../../../components/corfedo/Markdown';
import { usePageFrame } from '../../../components/corfedo/PageFrame';
import { ago, formatDateTime } from '../../../lib/time';
import { decodeContent } from '../../search/data/source';
import { repositoryValue } from '../../search/query/edit';
import { forbidden } from '../../security/data/queries';
import { QueryState } from '../../security/parts';
import { readmeQuery } from '../data/queries';
import { cn } from '@/lib/utils';
import { canonicalName, forgeHostOf, isCommitRef, isMarkdown, phaseLabels, refName, resolveRepositoryPath, shortCommit } from '../model';
import { CodeLink, RepositoryImage } from '../code/links';
import { NoCodeAccess } from '../parts';
import { tenantQuery } from '../../access/queries';
import { NextStepCallout } from './NextStepCallout';
import { overviewGrid, ReadmeSkeleton } from './skeleton';
import { SecurityCoverage } from './SecurityCoverage';
import { browsable, useRepository } from './context';
import { repositoryParamOf } from '../address';

/**
 * The repository Overview: README from the published build beside a compact list of facts the backend provides. Repository managers who do
 * not manage it under Settings see what keeps it from being indexed above.
 */
export function OverviewPage() {
  const scope = useSecurityScope();
  const repository = useRepository();
  const [headings, setHeadings] = useState<Heading[]>([]);
  const current = useCurrentSection(headings);
  const sourcesReadable = useQuery(tenantQuery(scope)).data?.permissions.includes('SourcesRead') ?? true;
  // Callers who read sources see the callout on the details page under Settings instead.
  return (
    <>
      {repository.permissions.includes('IndexingWrite') && !sourcesReadable && <NextStepCallout repository={repository} className="mb-6" />}
      {/* Both columns keep the body text size. */}
      <div className={overviewGrid}>
        <div className="min-w-0 text-sm leading-6">
          {browsable(repository) ? <Readme repository={repository} onHeadings={setHeadings} /> : <NotIndexed repository={repository} />}
        </div>
        <aside
          aria-label="About this repository"
          className={cn('grid gap-6 text-sm leading-6 lg:sticky lg:top-6', browsable(repository) && 'max-lg:row-start-1')}
        >
          <SearchInRepository repository={repository} />
          <Facts repository={repository} />
          {headings.length > 3 && (
            <nav aria-labelledby="readme-contents" className="grid gap-2 text-sm max-lg:hidden">
              <h2 id="readme-contents" className="text-xs text-muted-foreground">
                README contents
              </h2>
              <ul className="grid gap-1.5 border-l">
                {headings.map((heading) => (
                  <li key={heading.anchor}>
                    <a
                      href={`#${heading.anchor}`}
                      aria-current={heading.anchor === current ? 'location' : undefined}
                      className={cn(
                        '-ml-px block border-l-2 border-transparent pl-3 text-muted-foreground transition-colors duration-150 ease-out hover:text-foreground',
                        heading.anchor === current && 'border-primary-accent font-medium text-foreground',
                      )}
                    >
                      {heading.text}
                    </a>
                  </li>
                ))}
              </ul>
            </nav>
          )}
        </aside>
      </div>
    </>
  );
}

/**
 * The section being read: the last heading above a reading line, else the first. The line sits `offset` pixels below the top of
 * the page area and moves down to near its bottom over the last screen of scrolling, so short final sections, which never reach the
 * top, still become current one after another.
 */
function useCurrentSection(headings: readonly Heading[], offset = 96) {
  const { scroller } = usePageFrame();
  const [current, setCurrent] = useState<string>();
  useEffect(() => {
    if (!headings.length || !scroller) return;
    let frame = 0;
    const update = () => {
      frame = 0;
      const { scrollHeight, clientHeight, scrollTop } = scroller;
      const progress = Math.min(1, Math.max(0, 1 - (scrollHeight - clientHeight - scrollTop) / clientHeight));
      const line = scroller.getBoundingClientRect().top + offset + progress * Math.max(0, clientHeight - 2 * offset);
      const passed = headings.filter(
        (heading) => (document.getElementById(heading.anchor)?.getBoundingClientRect().top ?? Infinity) <= line,
      );
      setCurrent((passed.at(-1) ?? headings[0]).anchor);
    };
    const schedule = () => {
      frame ||= requestAnimationFrame(update);
    };
    update();
    scroller.addEventListener('scroll', schedule, { passive: true });
    window.addEventListener('resize', schedule);
    return () => {
      cancelAnimationFrame(frame);
      scroller.removeEventListener('scroll', schedule);
      window.removeEventListener('resize', schedule);
    };
  }, [headings, offset, scroller]);
  return current;
}

export function NotIndexed({ repository }: { repository: BrowserRepository }) {
  const text = !repository.indexingEnabled
    ? 'Indexing is turned off for this repository, so its code cannot be browsed or searched.'
    : repository.status === 'Failed'
      ? 'Indexing failed. The README and code appear once the repository is indexed.'
      : repository.status === 'Indexing'
        ? `Not indexed yet: ${phaseLabels[repository.build?.phase ?? 'Queued'].toLowerCase()}. The README and code appear once the repository is indexed.`
        : 'Not indexed yet. The README and code appear once the repository is indexed.';
  return (
    <p role="status" className="flex items-start gap-2 py-3 text-muted-foreground">
      <CircleDashedIcon className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
      {text}
    </p>
  );
}

function SearchInRepository({ repository }: { repository: BrowserRepository }) {
  const navigate = useNavigate();
  const [text, setText] = useState('');
  const filter = `repo:${repositoryValue(canonicalName(repository.forgeOrigin, repository.name))}`;
  return (
    <form
      role="search"
      onSubmit={(event) => {
        event.preventDefault();
        void navigate({ to: '/search', search: { q: `${text.trim()} ${filter}`.trim() } });
      }}
    >
      <label htmlFor="repository-search" className="sr-only">
        Search in this repository
      </label>
      <SearchInput id="repository-search" value={text} onValueChange={setText} placeholder="Search in this repository" />
    </form>
  );
}

/** What the backend knows of the repository: indexed ref, published build, its commit's date, source and security coverage. */
export function Facts({ repository }: { repository: BrowserRepository }) {
  return (
    <dl className="grid gap-3 text-sm">
      <Fact label="Indexed ref">
        {!repository.publishedRef ? (
          <span className="text-muted-foreground">Not indexed yet</span>
        ) : isCommitRef(repository.publishedRef) ? (
          <>
            Pinned commit <span className="font-mono text-code">{shortCommit(repository.publishedRef)}</span>
          </>
        ) : (
          <span className="font-mono text-code">{refName(repository.publishedRef)}</span>
        )}
      </Fact>
      {repository.publishedCommit && repository.publishedAt && (
        <Fact label="Indexed commit">
          <span className="font-mono text-code">{shortCommit(repository.publishedCommit)}</span>{' '}
          <time dateTime={repository.publishedAt} title={formatDateTime(repository.publishedAt)} className="text-muted-foreground tabular">
            {ago(repository.publishedAt)}
          </time>
        </Fact>
      )}
      {repository.publishedCommitDate && (
        <Fact label="Last commit">
          <time dateTime={repository.publishedCommitDate} className="tabular">
            {formatDateTime(repository.publishedCommitDate)}
          </time>
        </Fact>
      )}
      <Fact label="Source">
        {forgeHostOf(repository.forgeOrigin)} · {repository.public ? 'Public' : 'Private'}
        {repository.archived && ' · Archived'}
        {repository.fork && ' · Fork'}
      </Fact>
      <SecurityCoverage repository={repository}>{(content) => <Fact label="Security">{content}</Fact>}</SecurityCoverage>
    </dl>
  );
}

function Fact({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="grid gap-0.5">
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className="min-w-0 wrap-break-word">{children}</dd>
    </div>
  );
}

type Heading = ReturnType<typeof documentHeadings>[number];

/** The README of the published build; its second-level headings go to `onHeadings` for the contents list. */
export function Readme({
  repository,
  onHeadings,
  size,
}: {
  repository: BrowserRepository;
  onHeadings?: (headings: Heading[]) => void;
  size?: 'base' | 'sm';
}) {
  const scope = useSecurityScope();
  const query = useQuery(readmeQuery(scope, repository.repositoryId, repository.publishedCommit!));
  const file = query.data?.status === 'Found' ? query.data.file : undefined;
  const content = file && isMarkdown(file.path) ? file.content : undefined;
  const reveal = useReveal(!query.data, repository.repositoryId);
  useEffect(() => {
    onHeadings?.(content ? documentHeadings(decodeContent(content).text) : []);
  }, [content, onHeadings]);
  if (query.isError && forbidden(query.error)) return <NoCodeAccess />;
  if (!query.data) return <QueryState query={query} loading="Loading README…" skeleton={<ReadmeSkeleton />} />;
  if (query.data.status === 'NotFound') return <p className="py-3 text-muted-foreground">No README in the repository root.</p>;
  if (!file) return <Unreadable />;
  // Links and images follow the commit the README was read at.
  const revision = query.data.revision!;
  const { text, invalid } = decodeContent(file.content);
  const markdown = isMarkdown(file.path);
  // A Markdown README continues the skeleton while it is formatted and fades in itself.
  return (
    <article aria-labelledby="readme-title" className={cn('min-w-0', !markdown && reveal)}>
      <header className="mb-4 flex flex-wrap items-center gap-x-3 gap-y-1 border-b pb-2">
        <h2 id="readme-title" className="flex items-center gap-2 font-medium">
          <BookOpenIcon className="size-4 text-muted-foreground" aria-hidden="true" />
          <CodeLink
            repository={repositoryParamOf(repository)}
            path={file.path}
            className="font-mono text-code text-foreground hover:underline"
          >
            {file.path}
          </CodeLink>
        </h2>
        {(file.truncated || invalid) && (
          <span className="text-xs text-muted-foreground">
            {[file.truncated && 'Showing the first part of the file', invalid && 'Contains invalid characters'].filter(Boolean).join(' · ')}
          </span>
        )}
      </header>
      {markdown ? (
        <Markdown
          text={text}
          document
          loading="Loading README…"
          loadingShown={!!reveal}
          size={size}
          className="max-w-[80ch]"
          relativeLink={(href, children) => {
            const path = resolveRepositoryPath(file.path, href);
            return (
              path && (
                <CodeLink repository={repositoryParamOf(repository)} path={path} className="link">
                  {children}
                </CodeLink>
              )
            );
          }}
          image={(src, alt, size) => (
            <RepositoryImage
              repositoryId={repository.repositoryId}
              revision={revision}
              documentPath={file.path}
              src={src}
              alt={alt}
              size={size}
            />
          )}
        />
      ) : (
        <pre className="max-w-[80ch] overflow-x-auto font-mono text-code whitespace-pre-wrap">{text}</pre>
      )}
    </article>
  );
}

function Unreadable() {
  return <Status busy={false}>The indexed code cannot be read right now. Try again shortly.</Status>;
}
