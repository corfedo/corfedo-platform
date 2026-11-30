import { useEffect, useMemo, useRef, useState } from 'react';
import { useInfiniteQuery, useQuery, type InfiniteData, type UseInfiniteQueryResult } from '@tanstack/react-query';
import { Link, useNavigate, useSearch } from '@tanstack/react-router';
import { PackageIcon, ShieldAlertIcon, TriangleAlertIcon } from 'lucide-react';
import type {
  BrowserDependencyCoverageState,
  BrowserDependencyProjectPage,
  BrowserDependencyTreeRow,
  BrowserRepositoryDependencyPage,
  BrowserRepositoryDependencyRow,
  BrowserSecurityState,
} from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Failure } from '../../../components/Primitives';
import { DataTable, TableSkeleton, cellLink, type Column } from '../../../components/corfedo/DataTable';
import { ShortPath } from '../../../components/corfedo/Evidence';
import { FilterBar, type ActiveFilter, type FilterDefinition } from '../../../components/corfedo/FilterBar';
import { Pager, useCursorTrail } from '../../../components/corfedo/Pager';
import { usePreview } from '../../../components/corfedo/PreviewHost';
import { SegmentedControl } from '../../../components/corfedo/SegmentedControl';
import { Button } from '@/components/ui/button';
import { Skeleton } from '@/components/ui/skeleton';
import { cn } from '@/lib/utils';
import { conflict } from '../../security/data/queries';
import { dependencyToken, ecosystemNames, ecosystemOf, packageFilter, parseDependencyToken, type UseKey } from '../../security/model';
import { ReferencePreviewHost } from '../../references/ReferencePreview';
import { QueryState, SeverityBadge } from '../../security/parts';
import { ecosystemValues, type DependenciesSearch } from '../../security/search';
import {
  dependenciesQuery,
  dependencyUseQuery,
  matchesQuery,
  projectsQuery,
  type DependenciesQuery,
  type MatchFilter,
} from '../data/queries';
import { useRepository } from '../repository/context';
import { repositoryParamOf } from '../address';
import { DependencyTree, type TreeSelection } from './DependencyTree';
import {
  analysisNote,
  contextText,
  fileContexts,
  filteredTree,
  findingsStatus,
  plural,
  projectKey,
  revealed,
  rowUses,
  samePackage,
  versionText,
} from './model';

const filterKeys = ['ecosystem', 'vulnerable'] as const;

const unavailableText: Partial<Record<BrowserDependencyCoverageState, string>> = {
  NotIndexed: 'Dependencies are listed once the repository is indexed.',
  Disabled: 'Dependency analysis is turned off for this repository.',
  Pending: 'Dependencies are being analyzed. Check back in a few minutes.',
  Failed: 'Dependency analysis failed for the indexed commit.',
};

/** The tree row a use token names, for the tint of its other places: its file, package and version or constraint. */
const useRow = (use: UseKey) => ({
  kind: use.origin === 'Installed' ? ('Package' as const) : ('Requirement' as const),
  canonicalName: use.name,
  text: use.text,
  path: use.path,
  ecosystem: use.ecosystem,
});

/**
 * The repository's dependencies: a tree by project, or all packages in one
 * table, with filters and the dependency preview. Selecting a row never expands, collapses or scrolls the tree; a page opened with a
 * dependency preview expands the path to it once and scrolls only when the row is out of view.
 */
export function DependenciesPage() {
  const repository = useRepository();
  const scope = useSecurityScope();
  const search = useSearch({ from: '/workspace/repositories/$repository/dependencies' }) as DependenciesSearch;
  const navigate = useNavigate({ from: '/repositories/$repository/dependencies' });
  const go = (next: Partial<DependenciesSearch>, replace = false) =>
    navigate({ search: (previous) => ({ ...previous, ...next }), replace });
  const preview = usePreview(search.preview);
  const securityRead = repository.permissions.includes('SecurityRead');
  const projects = useInfiniteQuery(projectsQuery(scope, repository.repositoryId));
  const first = projects.data?.pages[0];
  const filter: MatchFilter = {
    q: search.q,
    ecosystem: search.ecosystem ? ecosystemOf(search.ecosystem) : undefined,
    vulnerable: search.vulnerable === '1' || undefined,
  };
  const filtered = !!(filter.q || filter.ecosystem || filter.vulnerable);

  const filters: ActiveFilter[] = filterKeys.flatMap((key) => (search[key] ? [{ key, value: search[key]! }] : []));
  const definitions: FilterDefinition[] = [
    {
      key: 'ecosystem',
      label: 'Ecosystem',
      icon: <PackageIcon />,
      options: ecosystemValues.map((value) => ({ value, label: ecosystemNames[ecosystemOf(value)!] })),
    },
    ...(securityRead
      ? [{ key: 'vulnerable', label: 'Findings', icon: <ShieldAlertIcon />, options: [{ value: '1', label: 'With findings' }] }]
      : []),
  ];
  const clear = () => go({ q: undefined, ecosystem: undefined, vulnerable: undefined, cursor: undefined });
  const view = search.view ?? 'projects';

  const unavailable = first && unavailableText[first.state];
  const header = first && first.revision && (
    <p className="text-muted-foreground tabular">
      {[
        plural(first.total, 'project', 'projects'),
        plural(first.packages, 'package', 'packages'),
        first.withFindings != null &&
          Number(first.withFindings) > 0 &&
          `${Number(first.withFindings).toLocaleString('en-US')} with findings`,
      ]
        .filter(Boolean)
        .join(' · ')}
    </p>
  );
  return (
    <>
      {!first ? (
        <QueryState query={projects} loading="Loading dependencies…" skeleton={<TreeSkeleton />} />
      ) : unavailable ? (
        <p className="py-3 text-muted-foreground">{unavailable}</p>
      ) : Number(first.total) === 0 ? (
        <p className="py-3 text-muted-foreground">No dependencies found in supported manifests.</p>
      ) : (
        <div className="grid gap-3">
          {header}
          <div className="flex flex-wrap items-start gap-2">
            <SegmentedControl
              label="View"
              value={view}
              onValueChange={(next) => go({ view: next === 'packages' ? 'packages' : undefined, cursor: undefined }, true)}
              options={[
                { value: 'projects', label: 'By project' },
                { value: 'packages', label: 'All packages' },
              ]}
            />
            {view === 'packages' && (
              <SegmentedControl
                label="Dependencies"
                value={search.all ? 'all' : 'direct'}
                onValueChange={(next) => go({ all: next === 'all' ? '1' : undefined, cursor: undefined }, true)}
                options={[
                  { value: 'direct', label: 'Direct' },
                  { value: 'all', label: 'All' },
                ]}
              />
            )}
            <div className="min-w-48 flex-1">
              <FilterBar
                label="Search and filter dependencies"
                definitions={definitions}
                filters={filters}
                placeholder="Filter packages"
                onFiltersChange={(next) =>
                  go({
                    ...Object.fromEntries(filterKeys.map((key) => [key, next.find((item) => item.key === key)?.value])),
                    cursor: undefined,
                  })
                }
                text={search.q}
                onText={(q) => go({ q: q?.trim() || undefined, cursor: undefined })}
              />
            </div>
          </div>
          {first.state === 'Partial' && (
            <p className="flex items-center gap-1.5 text-xs text-muted-foreground">
              <TriangleAlertIcon className="size-3.5 text-warning" aria-hidden="true" />
              Some dependency files could not be read, so this list may be incomplete.
            </p>
          )}
          {securityRead && analysisNote(first.securityState) && (
            <p className="text-xs text-muted-foreground">{analysisNote(first.securityState)}</p>
          )}
          {view === 'packages' ? (
            <AllPackages
              search={search}
              go={go}
              revision={first.revision!}
              selected={preview.token}
              onSelect={(token) => preview.start(token)}
              clear={filtered ? clear : undefined}
            />
          ) : (
            <ProjectTree
              key={first.revision}
              projects={projects}
              filter={filter}
              filtered={filtered}
              clear={clear}
              preview={preview}
              arrival={search.preview}
              security={securityRead}
            />
          )}
        </div>
      )}
      <ReferencePreviewHost preview={preview} overlay="page" />
    </>
  );
}

type ProjectsQuery = UseInfiniteQueryResult<InfiniteData<BrowserDependencyProjectPage>>;

/**
 * The tree by project. Without a filter its levels load as they expand; Expand all and a filter show the matching rows with the
 * shortest path to each, expanded. Projects start expanded when there are at most six, otherwise the first (the repository root comes
 * first); workflows start collapsed.
 */
function ProjectTree({
  projects: query,
  filter,
  filtered,
  clear,
  preview,
  arrival,
  security,
}: {
  projects: ProjectsQuery;
  filter: MatchFilter;
  filtered: boolean;
  clear: () => void;
  preview: ReturnType<typeof usePreview>;
  arrival?: string;
  security: boolean;
}) {
  const repository = useRepository();
  const scope = useSecurityScope();
  const pages = query.data!.pages,
    first = pages[0];
  const revision = first.revision!;
  const projects = useMemo(() => pages.flatMap((page) => page.projects), [pages]);
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(() => {
    const opened = projects.filter((project) => project.kind !== 'Workflows');
    return new Set((opened.length <= 6 ? opened : opened.slice(0, 1)).map((project) => projectKey(project.kind, project.path)));
  });
  const [expandAll, setExpandAll] = useState(false);
  // Rows expanded or collapsed while a filter or Expand all is shown, by that view.
  const [toggled, setToggled] = useState<{ view: string; open: ReadonlySet<string>; closed: ReadonlySet<string> }>({
    view: '',
    open: new Set(),
    closed: new Set(),
  });
  const [selectedKey, setSelectedKey] = useState<{ key: string; token: string; row: BrowserDependencyTreeRow }>();

  const fixedView = filtered || expandAll;
  const matches = useQuery({ ...matchesQuery(scope, repository.repositoryId, revision, filtered ? filter : {}), enabled: fixedView });
  const tree = useMemo(() => matches.data && filteredTree(matches.data.matches), [matches.data]);
  const viewKey = JSON.stringify(filtered ? filter : 'all');
  const current = toggled.view === viewKey ? toggled : { view: viewKey, open: new Set<string>(), closed: new Set<string>() };
  const shown = useMemo(() => {
    if (!fixedView || !tree) return expanded;
    const keys = new Set([...tree.projects, ...tree.children.keys(), ...current.open]);
    for (const key of current.closed) keys.delete(key);
    return keys;
  }, [fixedView, tree, expanded, current]);

  const toggle = (key: string, open: boolean) => {
    if (fixedView) {
      const next = { view: viewKey, open: new Set(current.open), closed: new Set(current.closed) };
      if (open) {
        next.open.add(key);
        next.closed.delete(key);
      } else {
        next.closed.add(key);
        next.open.delete(key);
      }
      setToggled(next);
      return;
    }
    setExpanded((previous) => {
      const next = new Set(previous);
      if (open) next.add(key);
      else next.delete(key);
      return next;
    });
  };

  // A page opened with a dependency preview expands the path to the use once and scrolls only when its row is out of view.
  const initial = useRef(arrival && parseDependencyToken(arrival) ? arrival : undefined);
  const target = initial.current ? parseDependencyToken(initial.current) : undefined;
  const use = useQuery({
    ...dependencyUseQuery(scope, repository.repositoryId, {
      path: target?.path ?? '',
      ecosystem: target?.ecosystem ?? 'Npm',
      name: target?.name ?? '',
      origin: target?.origin ?? 'Installed',
      text: target?.text ?? '',
      location: target?.location,
      ordinal: target?.ordinal,
      revision: target?.revision,
    }),
    enabled: !!target,
  });
  const [scrollTo, setScrollTo] = useState<string>();
  useEffect(() => {
    if (!use.data || !initial.current) return;
    const reveal = revealed(use.data);
    const token = initial.current;
    initial.current = undefined;
    if (!reveal) return;
    setExpanded((previous) => new Set([...previous, ...reveal.expanded]));
    setSelectedKey({ key: reveal.selected, token, row: use.data.row! });
    setScrollTo(reveal.selected);
  }, [use.data]);

  // The selected row's own fields when it was selected here or revealed, which a token from a link may spell differently.
  const chosen = selectedKey && selectedKey.token === preview.token ? selectedKey : undefined;
  const selectedUse = preview.token ? parseDependencyToken(preview.token) : undefined;
  const reference = chosen?.row ?? (selectedUse && useRow(selectedUse));
  const selection: TreeSelection = { key: chosen?.key, same: (row) => !!reference && samePackage(row, reference) };
  const select = (row: BrowserDependencyTreeRow, key: string) => {
    // A local row is the repository's own structure, not a package: selecting it expands or collapses it.
    if (row.sourceKind === 'Local') {
      toggle(key, !shown.has(key));
      return;
    }
    const token = dependencyToken({
      repositoryId: repository.repositoryId,
      path: row.path,
      ecosystem: row.ecosystem,
      name: row.canonicalName,
      origin: row.kind === 'Package' ? 'Installed' : row.ecosystem === 'GithubActions' ? 'Action' : 'Declared',
      text: row.text,
      location: row.location ?? undefined,
      ordinal: row.ordinal == null ? undefined : Number(row.ordinal),
      revision,
    });
    setSelectedKey({ key, token, row });
    preview.start(token);
  };

  const visible =
    fixedView && tree ? projects.filter((project) => tree.projects.includes(projectKey(project.kind, project.path))) : projects;
  return (
    <div className="grid gap-3">
      {!filtered && (
        <div className="flex justify-end gap-1">
          <Button variant="ghost" size="sm" onClick={() => setExpandAll(true)} disabled={expandAll}>
            Expand all
          </Button>
          <Button
            variant="ghost"
            size="sm"
            onClick={() => {
              setExpandAll(false);
              setExpanded(new Set());
              setToggled({ view: '', open: new Set(), closed: new Set() });
            }}
          >
            Collapse all
          </Button>
        </div>
      )}
      {fixedView && !tree ? (
        <QueryState query={matches} loading={filtered ? 'Finding matching packages…' : 'Expanding…'} skeleton={<TreeSkeleton />} />
      ) : fixedView && visible.length === 0 ? (
        <p className="py-3 text-muted-foreground">
          No dependencies match these filters.{' '}
          <button type="button" className="font-medium link" onClick={clear}>
            Clear filters
          </button>
        </p>
      ) : (
        <DependencyTree
          repositoryId={repository.repositoryId}
          repositoryName={repository.name.split('/').at(-1) ?? repository.name}
          address={repositoryParamOf(repository)}
          revision={revision}
          projects={visible}
          security={security}
          securityState={first.securityState}
          fixed={fixedView ? tree?.children : undefined}
          projectsMore={query.hasNextPage && !query.isFetchNextPageError}
          onMoreProjects={() => {
            if (!query.isFetchingNextPage) void query.fetchNextPage();
          }}
          expanded={shown}
          onToggle={toggle}
          selection={selection}
          onSelect={select}
          reveal={scrollTo}
          onRevealed={() => setScrollTo(undefined)}
        />
      )}
      {fixedView && matches.data?.truncated && (
        <p className="text-xs text-muted-foreground">
          {filtered
            ? 'Showing the first 500 matches. Narrow the filter to see the others.'
            : 'Showing the first 500 packages. Filter to find the others.'}
        </p>
      )}
      {query.isFetchNextPageError && !fixedView && (
        <Failure className="my-0" error={query.error} retry={() => void query.fetchNextPage()} />
      )}
    </div>
  );
}

function TreeSkeleton() {
  return (
    <div className="grid gap-2 rounded-lg border bg-card p-3">
      {[48, 36, 40, 28, 44].map((width, index) => (
        <Skeleton key={index} className="h-3" style={{ width: `${width}%`, marginLeft: `${(index % 3) * 1.25}rem` }} />
      ))}
    </div>
  );
}

// ------------------------------------------------------------------------------------------------------------ All packages

/**
 * One row per package, version and use across the projects, by name, with cursor paging: the direct dependencies, or all with `all=1`.
 * Selecting a row opens its preview.
 */
function AllPackages({
  search,
  go,
  revision,
  selected,
  onSelect,
  clear,
}: {
  search: DependenciesSearch;
  go: (next: Partial<DependenciesSearch>, replace?: boolean) => void;
  revision: string;
  selected?: string;
  onSelect: (token: string) => void;
  clear?: () => void;
}) {
  const repository = useRepository();
  const scope = useSecurityScope();
  const securityRead = repository.permissions.includes('SecurityRead');
  // Direct dependencies by default: declarations and action references are direct, packages no direct dependency reaches are not.
  const filter: DependenciesQuery = {
    q: search.q,
    ecosystem: search.ecosystem ? ecosystemOf(search.ecosystem) : undefined,
    vulnerable: search.vulnerable === '1' || undefined,
    directness: search.all ? undefined : 'Direct',
    cursor: search.cursor,
  };
  const result = useQuery({ ...dependenciesQuery(scope, repository.repositoryId, filter), placeholderData: (previous) => previous });
  const pager = useCursorTrail(search.cursor, { ...filter, cursor: undefined }, (cursor) => go({ cursor }));
  // Another serving commit invalidates the cursor, so the list restarts at the first page.
  const [restarted, setRestarted] = useState(false);
  const stale = result.isError && conflict(result.error) && !!search.cursor;
  useEffect(() => {
    if (!stale) return;
    setRestarted(true);
    go({ cursor: undefined }, true);
  }, [stale]);
  const data = result.data;
  const token = (row: BrowserRepositoryDependencyRow) => {
    const { file, use } = rowUses(row)[0];
    return dependencyToken({
      repositoryId: repository.repositoryId,
      path: file.path,
      ecosystem: row.ecosystem,
      name: row.canonicalName,
      origin: row.origin,
      text: row.text,
      location: use.location ?? undefined,
      ordinal: Number(use.ordinal),
      revision,
    });
  };
  const columns = packageColumns(repositoryParamOf(repository), data, !!filter.vulnerable);
  const shown = securityRead ? columns : columns.filter((column) => column.header !== 'Findings');
  return (
    <>
      {result.isError && data && !stale && <Failure error={result.error} retry={() => void result.refetch()} />}
      {restarted && (
        <p role="status" className="text-muted-foreground">
          The repository was indexed again, so the list starts from the first page.
        </p>
      )}
      <DataTable
        caption="All packages"
        columns={shown}
        rows={data?.rows}
        rowKey={(row) => `${row.origin}:${row.directness}:${row.text}:${row.files[0].path}:${row.files[0].uses[0].ordinal}`}
        pending={<QueryState query={result} loading="Loading packages…" skeleton={<TableSkeleton columns={shown} />} />}
        empty={
          clear ? (
            <>
              No dependencies match these filters.{' '}
              <button type="button" className="font-medium link" onClick={clear}>
                Clear filters
              </button>
            </>
          ) : (
            'No dependencies found in supported manifests.'
          )
        }
        onSelect={(row) => onSelect(token(row))}
        selected={(row) => !!selected && token(row) === selected}
        footer={
          data && (
            <Pager
              next={
                data.nextCursor
                  ? () => {
                      setRestarted(false);
                      pager.next(data.nextCursor!);
                    }
                  : undefined
              }
              previous={pager.previous}
              first={pager.first}
            />
          )
        }
      />
    </>
  );
}

const kindText = (row: BrowserRepositoryDependencyRow) =>
  row.origin === 'Action'
    ? 'Workflow'
    : row.origin === 'Declared'
      ? row.ecosystem === 'Docker'
        ? 'Image'
        : 'Declared'
      : row.directness === 'Unknown'
        ? 'Directness unknown'
        : row.directness;

// With the findings filter a row lists only the uses with findings, so its file count says so.
function packageColumns(
  address: string,
  page: BrowserRepositoryDependencyPage | undefined,
  vulnerable: boolean,
): Column<BrowserRepositoryDependencyRow>[] {
  return [
    { header: 'Package', type: 'mono', primary: true, cell: (row) => row.name },
    {
      header: 'Version',
      maxWidth: 'sm',
      cell: (row) => (
        <span title={row.text} className="truncate font-mono text-code">
          {versionText(row) || '—'}
        </span>
      ),
    },
    {
      header: 'How it’s used',
      muted: true,
      cell: (row) => (
        <>
          {kindText(row)}
          {row.kind && row.kind !== 'Runtime' && <span> · {row.kind}</span>}
        </>
      ),
    },
    {
      header: 'File',
      maxWidth: 'sm',
      narrow: 'hide',
      cell: (row) => {
        if (row.files.length > 1)
          return (
            <span className="text-muted-foreground">
              {plural(row.files.length, 'file', 'files')}
              {vulnerable && ' with findings'}
            </span>
          );
        const file = row.files[0];
        const contexts = { ecosystem: row.ecosystem, contexts: fileContexts(row, file) },
          declared = row.origin !== 'Installed';
        return (
          <span className="flex min-w-0 items-center gap-1.5">
            <ShortPath path={file.path} />
            {contextText(contexts, declared) && (
              <span className="shrink-0 font-mono text-xs text-muted-foreground" title={contextText(contexts, declared, true)}>
                {contextText(contexts, declared)}
              </span>
            )}
          </span>
        );
      },
    },
    { header: 'Findings', cell: (row) => <FindingsCell address={address} row={row} state={page?.securityState} /> },
  ];
}

/**
 * A row's findings cell (findingsStatus): why advisories are not matched against it, its open and uncertain findings linking to the
 * repository's findings for its version, a range that allows affected versions, or the analysis state when it is not current. A clean row says nothing: the line above the
 * table says what that means.
 */
function FindingsCell({
  address,
  row,
  state,
}: {
  address: string;
  row: BrowserRepositoryDependencyRow;
  state?: BrowserSecurityState | null;
}) {
  const status = findingsStatus(row, state);
  if (status.kind === 'reason')
    return (
      <span className="text-muted-foreground" title={status.reason}>
        {status.label}
      </span>
    );
  if (status.kind === 'partial') return <span title={status.reason}>{status.label}</span>;
  if (status.kind === 'state') return <span className="text-muted-foreground">{status.text}</span>;
  if (status.kind !== 'findings') return null;
  const security = row.security!,
    open = Number(security.openFindings),
    uncertain = Number(security.uncertainFindings);
  return (
    <span className="inline-flex items-center gap-1.5">
      {security.severity && <SeverityBadge severity={security.severity} />}
      <Link
        to="/repositories/$repository/security"
        params={{ repository: address }}
        search={{
          package: packageFilter({ ecosystem: row.ecosystem, name: row.canonicalName }),
          version: security.subject ?? undefined,
          state: 'open,uncertain',
        }}
        className={cn(cellLink, 'tabular')}
      >
        {[open > 0 && `${open.toLocaleString('en-US')} open`, uncertain > 0 && `${uncertain.toLocaleString('en-US')} uncertain`]
          .filter(Boolean)
          .join(' · ')}
      </Link>
    </span>
  );
}
