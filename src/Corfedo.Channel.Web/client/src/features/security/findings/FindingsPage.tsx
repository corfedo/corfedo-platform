import type { ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useNavigate, useSearch } from '@tanstack/react-router';
import { ArrowUpIcon, BugIcon, CircleDotIcon, FolderGit2Icon, GaugeIcon, PackageIcon, ShieldAlertIcon } from 'lucide-react';
import type {
  BrowserFindingState,
  BrowserSecurityClassification,
  BrowserSecurityFinding,
  BrowserFindingSort,
} from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Failure } from '../../../components/Primitives';
import { DataTable, TableSkeleton, type Column } from '../../../components/corfedo/DataTable';
import { Pager, useCursorTrail } from '../../../components/corfedo/Pager';
import { usePreview, type Preview } from '../../../components/corfedo/PreviewHost';
import { FilterBar, SortMenu, type ActiveFilter, type FilterDefinition } from '../../../components/corfedo/FilterBar';
import {
  advisoryCompletion,
  coverageQuery,
  findingsQuery,
  packageCompletion,
  repositoryCompletion,
  type FindingQuery,
} from '../data/queries';
import {
  day,
  dependencyText,
  ecosystemNames,
  ecosystemOf,
  findingToken,
  packageFilter,
  parseFindingToken,
  parsePackageFilter,
  severityFilter,
  type Severity,
  capitalize,
  severityOptions,
} from '../model';
import { ClassificationBadge, CoverageLine, QueryState, SecurityFrame, SeverityBadge, StateBadge, PackageVersion } from '../parts';
import { classificationValues, ecosystemValues, findingStateValues, findingText, type FindingsSearch } from '../search';
import { repositoryQuery } from '../../repositories/data/queries';
import { canonicalName } from '../../repositories/model';
import { ReferencePreviewHost } from '../../references/ReferencePreview';

const listKeys = ['state', 'severity', 'classification'] as const;
const singleKeys = ['repository', 'ecosystem', 'package', 'version', 'upgrade', 'advisory'] as const;

/** URL parameters to tokens and back; the state default shows as a token until it is removed. */
function tokens(search: FindingsSearch): ActiveFilter[] {
  const state = search.state ?? 'open';
  return [
    ...listKeys.flatMap((key) =>
      (key === 'state' ? (state === 'all' ? '' : state) : (search[key] ?? ''))
        .split(',')
        .filter(Boolean)
        .map((value) => ({ key, value })),
    ),
    ...singleKeys.flatMap((key) => (search[key] ? [{ key, value: search[key]! }] : [])),
  ];
}

/** A version needs its package and an upgrade its version, so removing one removes what depends on it. */
function parameters(filters: ActiveFilter[]): Partial<FindingsSearch> {
  const join = (key: string) =>
    filters
      .filter((item) => item.key === key)
      .map((item) => item.value)
      .join(',') || undefined;
  const single = (key: (typeof singleKeys)[number]) => filters.find((item) => item.key === key)?.value;
  const pkg = single('package'),
    version = pkg ? single('version') : undefined;
  return {
    state: join('state') ?? 'all',
    severity: join('severity'),
    classification: join('classification'),
    cursor: undefined,
    ...Object.fromEntries(singleKeys.map((key) => [key, single(key)])),
    version,
    upgrade: version ? single('upgrade') : undefined,
  };
}

/** The Web API filter of the queue's URL state; a package filter carries its own ecosystem. */
export function findingFilter(search: FindingsSearch): FindingQuery {
  const pkg = search.package ? parsePackageFilter(search.package) : undefined;
  const state = search.state ?? 'open';
  return {
    q: search.q,
    state: state === 'all' ? undefined : state.split(',').map((value) => capitalize<BrowserFindingState>(value)),
    severity: search.severity?.split(',').flatMap((value) => severityFilter(capitalize<Severity>(value))),
    classification: search.classification?.split(',').map((value) => capitalize<BrowserSecurityClassification>(value)),
    repositoryId: search.repository,
    ecosystem: pkg?.ecosystem ?? (search.ecosystem ? ecosystemOf(search.ecosystem) : undefined),
    package: pkg?.name,
    version: search.version,
    upgrade: search.upgrade,
    advisory: search.advisory,
    sort: search.sort ? capitalize<BrowserFindingSort>(search.sort) : undefined,
    cursor: search.cursor,
  };
}

export function FindingsQueue() {
  const scope = useSecurityScope();
  const search = useSearch({ from: '/workspace/security/findings' }) as FindingsSearch;
  const navigate = useNavigate({ from: '/security/findings' });
  const go = (next: Partial<FindingsSearch>, replace = false) => navigate({ search: (previous) => ({ ...previous, ...next }), replace });
  const coverage = useQuery(coverageQuery(scope));
  const preview = usePreview(search.preview);
  return (
    <SecurityFrame page="Findings" preview={<ReferencePreviewHost preview={preview} />}>
      <FindingsTable
        search={search}
        go={go}
        preview={preview}
        coverage={
          coverage.data && <CoverageLine coverage={coverage.data.coverage} freshness={coverage.data.freshness} className="text-xs" />
        }
      />
    </SecurityFrame>
  );
}

/**
 * The findings table with its filters, sort and paging in `search`, and rows opening the finding in `preview`. With `repositoryId`
 * it lists one repository's findings, without the Repository filter and column.
 */
export function FindingsTable({
  search,
  go,
  preview,
  coverage,
  repositoryId,
}: {
  search: FindingsSearch;
  go: (next: Partial<FindingsSearch>, replace?: boolean) => void;
  preview: Preview;
  coverage?: ReactNode;
  repositoryId?: string;
}) {
  const scope = useSecurityScope();
  const fixed = repositoryId ? { ...search, repository: repositoryId } : search;
  const filters = tokens(fixed).filter((item) => !repositoryId || item.key !== 'repository');
  const query = findingFilter(fixed);
  const result = useQuery({ ...findingsQuery(scope, query), placeholderData: (previous) => previous });
  // The applied repository is named by its findings on the page, or else read by its ID.
  const applied = useQuery({ ...repositoryQuery(scope, fixed.repository ?? ''), enabled: !repositoryId && !!fixed.repository });
  const pager = useCursorTrail(search.cursor, { ...query, cursor: undefined }, (cursor) => go({ cursor }));
  const rows = result.data?.findings ?? [];
  const repositoryNames: [string, string][] = [
    ...(applied.data ? [[applied.data.repositoryId, canonicalName(applied.data.forgeOrigin, applied.data.name)] as [string, string]] : []),
    ...rows.map((item) => [item.repositoryId, item.repositoryName] as [string, string]),
  ];
  // Values seen on this page, plus the applied one, are offered first; typed text completes packages, advisories and repositories.
  // The applied value labels itself only when no loaded option names it, so it goes first and a known label replaces it.
  const known = (values: [string, string][], applied?: string) =>
    [...new Map([...(applied ? [[applied, applied] as [string, string]] : []), ...values]).entries()].map(([value, label]) => ({
      value,
      label,
    }));
  const definitions: FilterDefinition[] = [
    {
      key: 'state',
      label: 'State',
      icon: <CircleDotIcon />,
      multiple: true,
      options: findingStateValues.map((value) => ({ value, label: capitalize(value) })),
    },
    { key: 'severity', label: 'Severity', icon: <GaugeIcon />, multiple: true, options: severityOptions },
    {
      key: 'classification',
      label: 'Classification',
      icon: <BugIcon />,
      multiple: true,
      options: classificationValues.map((value) => ({ value, label: capitalize(value) })),
    },
    ...(repositoryId
      ? []
      : [
          {
            key: 'repository',
            label: 'Repository',
            icon: <FolderGit2Icon />,
            options: known(repositoryNames, search.repository),
            complete: repositoryCompletion(scope),
          },
        ]),
    {
      key: 'ecosystem',
      label: 'Ecosystem',
      icon: <PackageIcon />,
      options: ecosystemValues.map((value) => ({ value, label: ecosystemNames[ecosystemOf(value)!] })),
    },
    {
      key: 'package',
      label: 'Package',
      icon: <PackageIcon />,
      options: known(
        rows.map((item) => [packageFilter({ ecosystem: item.ecosystem, name: item.packageName }), item.packageName]),
        search.package,
      ),
      complete: packageCompletion(scope, search.ecosystem ? ecosystemOf(search.ecosystem) : undefined),
    },
    {
      key: 'advisory',
      label: 'Advisory',
      icon: <ShieldAlertIcon />,
      options: known(
        rows.map((item) => [item.advisory.advisoryId, item.advisory.advisoryId]),
        search.advisory,
      ),
      complete: advisoryCompletion(scope),
    },
    // Version and upgrade come from links. Defined only while applied, they label their tokens and are never offered to add.
    ...(search.version
      ? [{ key: 'version', label: 'Version', icon: <PackageIcon />, options: [{ value: search.version, label: search.version }] }]
      : []),
    ...(search.upgrade
      ? [{ key: 'upgrade', label: 'Upgrade to', icon: <ArrowUpIcon />, options: [{ value: search.upgrade, label: search.upgrade }] }]
      : []),
  ];
  const selected = preview.origin ? parseFindingToken(preview.origin) : undefined;
  const columns = repositoryId ? findingColumns.filter((column) => column.header !== 'Repository') : findingColumns;
  return (
    <>
      {result.isError && result.data && <Failure error={result.error} retry={() => void result.refetch()} />}
      <DataTable
        caption="Findings"
        columns={columns}
        rows={result.data?.findings}
        rowKey={(row) => `${row.repositoryId}.${row.findingId}`}
        pending={<QueryState query={result} loading="Loading findings…" skeleton={<TableSkeleton columns={columns} />} />}
        empty={
          <>
            No findings match these filters.
            {filters.length > 0 || search.q ? (
              <>
                {' '}
                <button type="button" className="font-medium link" onClick={() => go({ ...parameters([]), q: undefined })}>
                  Clear filters
                </button>
              </>
            ) : null}
          </>
        }
        onSelect={(finding) => preview.start(findingToken(finding))}
        selected={(row) => row.findingId === selected?.findingId && row.repositoryId === selected?.repositoryId}
        toolbar={
          <>
            <div className="flex items-start gap-2">
              <FilterBar
                label="Search and filter findings"
                definitions={definitions}
                filters={filters}
                onFiltersChange={(next) => go(parameters(next))}
                text={search.q}
                onText={(q) => go({ q: findingText(q), cursor: undefined })}
                minimumText={3}
                placeholder="Search or filter findings"
              />
              <SortMenu
                value={search.sort ?? 'severity'}
                onChange={(sort) => go({ sort, cursor: undefined }, true)}
                options={[
                  { value: 'severity', label: 'Severity' },
                  { value: 'newest', label: 'Newest' },
                  { value: 'repository', label: 'Repository' },
                ]}
              />
            </div>
            {coverage}
          </>
        }
        footer={
          result.data && (
            <Pager
              next={result.data.nextCursor ? () => pager.next(result.data!.nextCursor!) : undefined}
              previous={pager.previous}
              first={pager.first}
              count={{
                offset: pager.offset(query.limit ?? 50),
                rows: rows.length,
                total: Number(result.data.total),
                capped: result.data.totalCapped,
              }}
            />
          )
        }
      />
    </>
  );
}

const findingColumns: Column<BrowserSecurityFinding>[] = [
  {
    header: 'Severity',
    cell: (row) => (
      <span className="flex gap-1">
        <SeverityBadge severity={row.severity} />
        <ClassificationBadge classification={row.advisory.classification} />
      </span>
    ),
  },
  {
    header: 'Advisory',
    primary: true,
    maxWidth: 'sm',
    cell: (row) => (
      <>
        {row.advisory.title ?? row.advisory.advisoryId}
        <span className="block font-mono text-xs text-muted-foreground">{row.advisory.advisoryId}</span>
      </>
    ),
  },
  { header: 'Package', cell: (row) => <PackageVersion name={row.packageName} version={row.subject} /> },
  { header: 'Repository', type: 'mono', cell: (row) => row.repositoryName },
  { header: 'Dependency', muted: true, narrow: 'hide', cell: (row) => dependencyText(row) },
  {
    header: 'Fixed in',
    type: 'mono',
    maxWidth: 'sm',
    narrow: 'hide',
    cell: (row) => row.fixedVersions.join(', ') || <span className="font-sans text-muted-foreground">—</span>,
  },
  { header: 'State', cell: (row) => <StateBadge state={row.state} /> },
  { header: 'Detected', type: 'date', narrow: 'hide', cell: (row) => day(row.firstDetectedAt) },
];
