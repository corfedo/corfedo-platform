import { Fragment, useEffect, useState, type KeyboardEvent, type MouseEvent, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { ChevronRightIcon } from 'lucide-react';
import type { BrowserPackageUsageVersion, BrowserPackageUse, BrowserPackageUseRepository } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Failure } from '../../../components/Primitives';
import { cellLink } from '../../../components/corfedo/DataTable';
import { Pager, useCursorTrail } from '../../../components/corfedo/Pager';
import type { Preview } from '../../../components/corfedo/PreviewHost';
import { useReveal } from '../../../components/corfedo/Skeletons';
import { cn } from '@/lib/utils';
import { repositoryParam } from '../../repositories/address';
import { conflict, packageUsesQuery } from '../data/queries';
import { dependencyToken, packageFilter, parseDependencyToken, partlyAffected, type PackageKey } from '../model';
import { QueryState, SeverityBadge } from '../parts';
import { highest, joinParts, shortVersion, useParts, usesSummaryParts, type UseParts } from './model';

const head = 'h-8 px-3 text-left text-xs font-medium text-muted-foreground whitespace-nowrap';
const rowClass = cn(
  'relative border-t transition-colors duration-150 ease-out first:border-t-0 focus-visible:-outline-offset-2',
  'max-md:grid max-md:grid-cols-[minmax(0,1fr)] max-md:gap-y-1 max-md:py-1.5',
);
const cell = 'h-9 px-3 py-1.5 align-middle max-md:h-auto max-md:py-0';
const labelled =
  'max-md:flex max-md:items-baseline max-md:gap-2 max-md:before:w-28 max-md:before:shrink-0 max-md:before:text-xs max-md:before:text-muted-foreground max-md:before:content-[attr(data-label)]';
const selectable = 'cursor-pointer hover:bg-accent active:bg-foreground/10';
const selectedRow = 'bg-selected shadow-[inset_2px_0_0_var(--primary)] hover:bg-selected';

/**
 * The repositories using a package, or one version of it, as a tree table: a repository with one use is a preview row opening that use
 * in `preview`; one with several summarises them and expands in place to a preview row per use. Previous/Next page by repository; a
 * changed usage restarts at the first page. Without `findings`, for an ecosystem whose advisories aren't checked, there is no Findings column.
 */
export function PackageRepositories({
  pkg,
  version,
  findings,
  cursor,
  onCursor,
  preview,
}: {
  pkg: PackageKey;
  version?: BrowserPackageUsageVersion;
  findings: boolean;
  cursor?: string;
  onCursor: (cursor?: string) => void;
  preview: Preview;
}) {
  const scope = useSecurityScope();
  const [revision, setRevision] = useState<string>();
  const filter = { ...pkg, origin: version?.origin, text: version?.text };
  const query = useQuery({
    ...packageUsesQuery(scope, { ...filter, revision: cursor ? revision : undefined, cursor }),
    placeholderData: (previous) => previous,
  });
  const pager = useCursorTrail(cursor, filter, onCursor);
  const [restarted, setRestarted] = useState(false);
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(new Set());
  const stale = query.isError && conflict(query.error) && !!cursor;
  useEffect(() => {
    if (!stale) return;
    setRestarted(true);
    onCursor(undefined);
  }, [stale, onCursor]);
  const page = query.data;
  useEffect(() => {
    if (page) setRevision(page.revision);
  }, [page]);
  const reveal = useReveal(!page);
  const toggle = (id: string) =>
    setExpanded((previous) => {
      const next = new Set(previous);
      if (!next.delete(id)) next.add(id);
      return next;
    });
  const open = preview.origin ? parseDependencyToken(preview.origin) : undefined;
  const rows = {
    preview,
    findings,
    selected: (repository: BrowserPackageUseRepository, use: BrowserPackageUse) =>
      !!open &&
      open.repositoryId === repository.repositoryId &&
      open.path === use.path &&
      open.origin === use.origin &&
      open.text === use.text &&
      open.location === (use.location ?? undefined),
  };
  const chained = page?.repositories.some((repository) =>
    repository.uses.some((use) => use.via.length > 0 && Number(use.openFindings) + Number(use.uncertainFindings) > 0),
  );
  return (
    <section aria-label="Repositories" className="grid gap-3">
      {restarted && (
        <p role="status" className="text-muted-foreground">
          The repositories changed, so the list starts from the first page.
        </p>
      )}
      {query.isError && page && !stale && <Failure error={query.error} retry={() => void query.refetch()} />}
      {!page ? (
        <QueryState query={query} loading="Loading repositories…" />
      ) : page.repositories.length === 0 ? (
        <p className={cn('py-3 text-muted-foreground', reveal)}>No analysed repository uses {version ? 'this version' : 'this package'}.</p>
      ) : (
        <div className={cn('overflow-x-auto rounded-lg border bg-card max-md:overflow-visible', reveal)}>
          <table className="w-full border-collapse max-md:block md:min-w-[44rem] md:table-fixed">
            <caption className="sr-only">Repositories using {pkg.name}</caption>
            {/* Set widths keep the columns in place from page to page; the repository name takes the rest and cells truncate. */}
            <thead className="sticky top-0 z-[2] bg-card shadow-[inset_0_-1px_0_var(--border)] max-md:sr-only">
              <tr>
                <th scope="col" className={head}>
                  Repository
                </th>
                {!version && (
                  <th scope="col" className={head} style={{ width: '9rem' }}>
                    Version
                  </th>
                )}
                <th scope="col" className={head} style={{ width: '38%' }}>
                  How it’s used
                </th>
                {findings && (
                  <th scope="col" className={head} style={{ width: '12rem' }}>
                    Findings
                  </th>
                )}
              </tr>
            </thead>
            <tbody className="max-md:block">
              {page.repositories.map((repository) => {
                const shown = expanded.has(repository.repositoryId);
                return (
                  <Fragment key={repository.repositoryId}>
                    <RepositoryRow
                      pkg={pkg}
                      repository={repository}
                      open={shown}
                      onToggle={() => toggle(repository.repositoryId)}
                      rows={rows}
                      versioned={!version}
                    />
                    {shown &&
                      repository.uses.map((use) => (
                        <UseRow
                          key={`${use.path}|${use.origin}|${use.text}|${use.location ?? ''}`}
                          pkg={pkg}
                          repository={repository}
                          use={use}
                          rows={rows}
                          versioned={!version}
                        />
                      ))}
                  </Fragment>
                );
              })}
            </tbody>
          </table>
        </div>
      )}
      {chained && (
        <p className="text-xs text-muted-foreground">
          A chain shows how a lockfile pulls the package in. It doesn’t mean the vulnerable code is called.
        </p>
      )}
      {page && (
        <Pager
          next={
            page.nextCursor
              ? () => {
                  setRestarted(false);
                  pager.next(page.nextCursor!);
                }
              : undefined
          }
          previous={pager.previous}
          first={pager.first}
        />
      )}
    </section>
  );
}

type Rows = { preview: Preview; findings: boolean; selected: (repository: BrowserPackageUseRepository, use: BrowserPackageUse) => boolean };

/** The attributes of a row that opens a use in the preview on click, Enter or Space, outside the links and buttons it holds. */
function previewRow(pkg: PackageKey, repository: BrowserPackageUseRepository, use: BrowserPackageUse, { preview, selected }: Rows) {
  const select = (event: MouseEvent | KeyboardEvent) => {
    if ((event.target as Element).closest('a, button')) return;
    if ('key' in event) {
      if ((event.key !== 'Enter' && event.key !== ' ') || event.target !== event.currentTarget) return;
      event.preventDefault();
    }
    preview.start(
      dependencyToken({
        repositoryId: repository.repositoryId,
        path: use.path,
        ecosystem: pkg.ecosystem,
        name: pkg.name,
        origin: use.origin,
        text: use.text,
        location: use.location ?? undefined,
      }),
    );
  };
  const active = selected(repository, use);
  return {
    tabIndex: 0,
    'aria-selected': active,
    'data-preview-keep': '',
    onClick: select,
    onKeyDown: select,
    className: cn(selectable, active && selectedRow),
  };
}

function RepositoryRow({
  pkg,
  repository,
  open,
  onToggle,
  rows,
  versioned,
}: {
  pkg: PackageKey;
  repository: BrowserPackageUseRepository;
  open: boolean;
  onToggle: () => void;
  rows: Rows;
  versioned: boolean;
}) {
  const single = repository.uses.length === 1 ? repository.uses[0] : undefined;
  const address = repositoryParam({ repositoryId: repository.repositoryId, name: repository.repositoryName });
  const versions = [...new Set(repository.uses.map((use) => use.text))];
  const { className, ...row } = single
    ? previewRow(pkg, repository, single, rows)
    : {
        className: selectable,
        onClick: (event: MouseEvent) => {
          if (!(event.target as Element).closest('a, button')) onToggle();
        },
      };
  return (
    <tr className={cn(rowClass, className)} aria-expanded={single ? undefined : open} {...row}>
      <td className={cn(cell, 'max-md:whitespace-normal')}>
        <span className="flex min-w-0 items-center gap-2">
          {single ? (
            <span className="size-6 shrink-0 max-md:hidden" />
          ) : (
            <button
              type="button"
              aria-label={`${open ? 'Collapse' : 'Expand'} ${repository.repositoryName}`}
              onClick={onToggle}
              className="relative z-[1] inline-flex size-6 shrink-0 items-center justify-center rounded-sm text-muted-foreground hover:bg-accent hover:text-foreground"
            >
              <ChevronRightIcon className={cn('size-4 transition-transform duration-150', open && 'rotate-90')} aria-hidden="true" />
            </button>
          )}
          {single ? (
            <span className="truncate font-mono text-code">{repository.repositoryName}</span>
          ) : (
            <Link
              to="/repositories/$repository/dependencies"
              params={{ repository: address }}
              search={{ q: pkg.name }}
              className="relative z-[1] truncate font-mono text-code hover:underline"
            >
              {repository.repositoryName}
            </Link>
          )}
        </span>
      </td>
      {versioned && (
        <td data-label="Version" className={cn(cell, labelled)}>
          <span className="block min-w-0 truncate font-mono text-code" title={versions.join(', ')}>
            {versions.map((text) => shortVersion(text) || '—').join(', ')}
          </span>
        </td>
      )}
      <td data-label="How it’s used" className={cn(cell, labelled, 'text-muted-foreground')}>
        {single ? <UseText use={single} /> : <PartsText parts={usesSummaryParts(repository.uses)} />}
      </td>
      {rows.findings && (
        <td data-label="Findings" className={cn(cell, labelled)}>
          <Findings pkg={pkg} repository={repository} uses={repository.uses} />
        </td>
      )}
    </tr>
  );
}

function UseRow({
  pkg,
  repository,
  use,
  rows,
  versioned,
}: {
  pkg: PackageKey;
  repository: BrowserPackageUseRepository;
  use: BrowserPackageUse;
  rows: Rows;
  versioned: boolean;
}) {
  const { className, ...row } = previewRow(pkg, repository, use, rows);
  return (
    <tr className={cn(rowClass, className)} {...row}>
      <td className={cn(cell, 'max-md:whitespace-normal')} style={{ paddingLeft: '2.75rem' }}>
        <span className="block min-w-0 truncate font-mono text-code text-muted-foreground">{use.path}</span>
      </td>
      {versioned && (
        <td data-label="Version" className={cn(cell, labelled)}>
          <span className="block min-w-0 truncate font-mono text-code" title={use.text}>
            {shortVersion(use.text) || '—'}
          </span>
        </td>
      )}
      <td data-label="How it’s used" className={cn(cell, labelled, 'text-muted-foreground')}>
        <UseText use={use} />
      </td>
      {rows.findings && (
        <td data-label="Findings" className={cn(cell, labelled)}>
          <Findings pkg={pkg} repository={repository} uses={[use]} />
        </td>
      )}
    </tr>
  );
}

function UseText({ use }: { use: BrowserPackageUse }) {
  return (
    <PartsText parts={useParts(use)}>
      {use.kind && use.kind !== 'Runtime' && (
        <span className="shrink-0 pl-2">
          <Tag>{use.kind}</Tag>
        </span>
      )}
    </PartsText>
  );
}

/**
 * A use text in one line whose lead truncates first, so the file it names stays visible; a tail longer than three quarters of the cell
 * truncates too. It fills the cell so that share is of the cell, not of the text.
 */
function PartsText({ parts, children }: { parts: UseParts; children?: ReactNode }) {
  return (
    <span className="flex min-w-0 flex-1 items-center" title={joinParts(parts)}>
      <span className="min-w-0 truncate">{parts.lead}</span>
      {parts.tail && <span className="max-w-[75%] shrink-0 truncate whitespace-pre">{parts.tail}</span>}
      {children}
    </span>
  );
}

/**
 * Open and uncertain findings of the uses, linking to the repository's findings for the package, or a range that allows affected
 * versions; nothing without security access.
 */
function Findings({
  pkg,
  repository,
  uses,
}: {
  pkg: PackageKey;
  repository: BrowserPackageUseRepository;
  uses: BrowserPackageUse[];
}): ReactNode {
  if (!repository.securityReadable)
    return (
      <span className="text-muted-foreground" title="You don’t have security access to this repository">
        —
      </span>
    );
  const open = uses.reduce((sum, use) => sum + Number(use.openFindings), 0),
    uncertain = uses.reduce((sum, use) => sum + Number(use.uncertainFindings), 0);
  if (open + uncertain === 0)
    return uses.some((use) => Number(use.partialOverlaps) > 0) ? (
      <span className="truncate" title={partlyAffected.reason}>
        {partlyAffected.label}
      </span>
    ) : (
      <span className="text-muted-foreground">—</span>
    );
  const severity = highest(uses.map((use) => use.severity));
  return (
    <span className="flex min-w-0 items-center gap-1.5 whitespace-nowrap">
      {severity && <SeverityBadge severity={severity} />}
      <Link
        to="/security/findings"
        search={{ repository: repository.repositoryId, package: packageFilter(pkg), state: 'open,uncertain' }}
        className={cn(cellLink, 'truncate tabular')}
      >
        {[open > 0 && `${open.toLocaleString('en-US')} open`, uncertain > 0 && `${uncertain.toLocaleString('en-US')} uncertain`]
          .filter(Boolean)
          .join(' · ')}
      </Link>
    </span>
  );
}

function Tag({ children }: { children: ReactNode }) {
  return <span className="inline-flex h-5 shrink-0 items-center rounded-sm bg-muted px-1.5 text-xs text-muted-foreground">{children}</span>;
}
