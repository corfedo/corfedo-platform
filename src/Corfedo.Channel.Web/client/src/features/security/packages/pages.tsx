import { useEffect, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link, useNavigate, useParams, useSearch } from '@tanstack/react-router';
import { ChevronRightIcon, PackageIcon, ShieldAlertIcon } from 'lucide-react';
import type {
  BrowserAdvisoryHeading,
  BrowserAdvisoryRow,
  BrowserPackageAffectingAdvisory,
  BrowserPackageDirectoryRow,
} from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Failure, PageTitle, Section } from '../../../components/Primitives';
import { DataTable, RowLink, TableSkeleton, type Column } from '../../../components/corfedo/DataTable';
import { FilterBar, type ActiveFilter, type FilterDefinition } from '../../../components/corfedo/FilterBar';
import { Pager, useCursorTrail, useSectionPages } from '../../../components/corfedo/Pager';
import { AskCorfedo } from '../../../components/corfedo/AskCorfedo';
import { PreviewScope, usePreview } from '../../../components/corfedo/PreviewHost';
import { Button } from '@/components/ui/button';
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from '@/components/ui/collapsible';
import { cn } from '@/lib/utils';
import { advisoriesQuery, conflict, forbidden, packageFindingsQuery, packagesQuery, usageQuery } from '../data/queries';
import {
  day,
  ecosystemNames,
  ecosystemOf,
  packageFilter,
  packageReference,
  packageToken,
  parsePackageToken,
  plural,
  type PackageKey,
} from '../model';
import { ClassificationBadge, QueryState, SecurityFrame, SeverityBadge } from '../parts';
import { ecosystemValues, type PackageSearch, type PackagesSearch } from '../search';
import { ReferencePreviewHost } from '../../references/ReferencePreview';
import { affectedVersionsText, affecting, shortVersion, upgradeText, versionEntries, type VersionEntry } from './model';
import { PackageRepositories } from './PackageRepositories';
import { NotFound } from '../../../components/corfedo/NotFound';

const page = 'mx-auto w-full max-w-7xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6';
const filterKeys = ['ecosystem', 'findings'] as const;

// ---------------------------------------------------------------------------------------------------------------- Directory

/**
 * The packages analysed repositories use: one search box, Ecosystem and With
 * findings, packages with findings first. Each row opens the package page.
 */
export function PackageDirectory() {
  const scope = useSecurityScope();
  const search = useSearch({ from: '/workspace/security/packages' }) as PackagesSearch;
  const navigate = useNavigate({ from: '/security/packages' });
  const go = (next: Partial<PackagesSearch>) => navigate({ search: (previous) => ({ ...previous, ...next }) });
  const filter = {
    q: search.q,
    ecosystem: search.ecosystem ? ecosystemOf(search.ecosystem) : undefined,
    findings: search.findings === '1' || undefined,
  };
  const result = useQuery({ ...packagesQuery(scope, { ...filter, cursor: search.cursor }), placeholderData: (previous) => previous });
  const pager = useCursorTrail(search.cursor, filter, (cursor) => go({ cursor }));
  // A changed directory invalidates the cursor, so the list restarts at the first page.
  const [restarted, setRestarted] = useState(false);
  const stale = result.isError && conflict(result.error) && !!search.cursor;
  useEffect(() => {
    if (!stale) return;
    setRestarted(true);
    navigate({ search: (previous) => ({ ...previous, cursor: undefined }), replace: true });
  }, [stale, navigate]);
  const data = result.data;
  const security = data?.rows.some((row) => row.openFindings != null) ?? false;
  const filters: ActiveFilter[] = filterKeys.flatMap((key) => (search[key] ? [{ key, value: search[key]! }] : []));
  const definitions: FilterDefinition[] = [
    {
      key: 'ecosystem',
      label: 'Ecosystem',
      icon: <PackageIcon />,
      options: ecosystemValues.map((value) => ({ value, label: ecosystemNames[ecosystemOf(value)!] })),
    },
    { key: 'findings', label: 'Findings', icon: <ShieldAlertIcon />, options: [{ value: '1', label: 'With findings' }] },
  ];
  const columns = security ? directoryColumns : directoryColumns.filter((column) => column.header !== 'Findings');
  return (
    <SecurityFrame page="Packages">
      {result.isError && data && !stale && <Failure error={result.error} retry={() => void result.refetch()} />}
      <DataTable
        caption="Packages"
        columns={columns}
        rows={data?.rows}
        rowKey={(row) => `${row.ecosystem}:${row.canonicalName}`}
        pending={<QueryState query={result} loading="Loading packages…" skeleton={<TableSkeleton columns={columns} />} />}
        empty={
          filters.length > 0 || search.q ? (
            <>
              No packages match these filters.{' '}
              <button
                type="button"
                className="font-medium link"
                onClick={() => go({ q: undefined, ecosystem: undefined, findings: undefined, cursor: undefined })}
              >
                Clear filters
              </button>
            </>
          ) : (
            'No analysed repository uses a package yet.'
          )
        }
        toolbar={
          <>
            <FilterBar
              label="Search and filter packages"
              definitions={definitions}
              filters={filters}
              placeholder="Search or filter packages"
              onFiltersChange={(next) =>
                go({
                  ...Object.fromEntries(filterKeys.map((key) => [key, next.find((item) => item.key === key)?.value])),
                  cursor: undefined,
                })
              }
              text={search.q}
              onText={(q) => go({ q: q?.trim() || undefined, cursor: undefined })}
            />
            {restarted && (
              <p role="status" className="text-muted-foreground">
                The packages changed, so the list starts from the first page.
              </p>
            )}
          </>
        }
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
              count={{ offset: pager.offset(50), rows: data.rows.length, total: Number(data.total), capped: false }}
            />
          )
        }
      />
    </SecurityFrame>
  );
}

const directoryColumns: Column<BrowserPackageDirectoryRow>[] = [
  {
    header: 'Package',
    primary: true,
    maxWidth: 'md',
    cell: (row) => (
      <RowLink
        to="/security/packages/$packageId"
        params={{ packageId: packageToken({ ecosystem: row.ecosystem, name: row.canonicalName }) }}
        className="font-mono text-code"
      >
        {row.name}
      </RowLink>
    ),
  },
  { header: 'Ecosystem', muted: true, cell: (row) => ecosystemNames[row.ecosystem] },
  { header: 'Repositories', type: 'number', cell: (row) => Number(row.repositories).toLocaleString('en-US') },
  {
    header: 'Versions',
    maxWidth: 'sm',
    cell: (row) => (
      <span className="inline-flex min-w-0 items-baseline gap-2">
        <span className="tabular">{Number(row.versions).toLocaleString('en-US')}</span>
        <span className="truncate font-mono text-code text-muted-foreground" title={row.newest.join(', ')}>
          {row.newest.map(shortVersion).join(', ')}
          {Number(row.versions) > row.newest.length && ', …'}
        </span>
      </span>
    ),
  },
  {
    header: 'Findings',
    cell: (row) => {
      const open = Number(row.openFindings ?? 0),
        uncertain = Number(row.uncertainFindings ?? 0);
      if (open + uncertain === 0) return <span className="text-muted-foreground">—</span>;
      return (
        <span className="inline-flex items-center gap-1.5">
          {row.severity && <SeverityBadge severity={row.severity} />}
          <span className="tabular">
            {[open > 0 && `${open.toLocaleString('en-US')} open`, uncertain > 0 && `${uncertain.toLocaleString('en-US')} uncertain`]
              .filter(Boolean)
              .join(' · ')}
          </span>
        </span>
      );
    },
  },
];

// ------------------------------------------------------------------------------------------------------------- Package page

/**
 * A package's use across the workspace: the versions in use with their
 * advisories and upgrade, selectable to narrow the page; the advisories affecting them; one table of the repositories using the package,
 * whose uses open in the preview; and, collapsed, every advisory published for it. For an ecosystem whose advisories aren't checked, a
 * line says so and the advisory columns and sections are left out.
 */
export function PackagePage() {
  const { packageId } = useParams({ from: '/workspace/security/packages/$packageId' });
  const key = parsePackageToken(packageId);
  return key ? (
    <Package packageKey={key} />
  ) : (
    <NotFound title="Package not found" action={<Link to="/security/packages">All packages</Link>}>
      This link doesn’t point to a package.
    </NotFound>
  );
}

function Package({ packageKey: key }: { packageKey: PackageKey }) {
  const scope = useSecurityScope();
  const navigate = useNavigate({ from: '/security/packages/$packageId' });
  const { packageId } = useParams({ from: '/workspace/security/packages/$packageId' });
  const search = useSearch({ from: '/workspace/security/packages/$packageId' }) as PackageSearch;
  const preview = usePreview(search.preview);
  const usage = useQuery(usageQuery(scope, key));
  const findings = useQuery(packageFindingsQuery(scope, key));
  const trail = (
    <>
      <Link to="/security" className="hover:underline">
        Security
      </Link>{' '}
      ›{' '}
      <Link to="/security/packages" search={{}} className="hover:underline">
        Packages
      </Link>
    </>
  );
  const actions = (
    <>
      <AskCorfedo
        reference={packageReference(key, search.version)}
        description={`Ask about ${search.version ? 'this version' : 'this package'} in a new conversation`}
      />
      <Button asChild variant="outline">
        <Link to="/search" search={{ q: `depends_on:${packageFilter(key)}` }}>
          Search code
        </Link>
      </Button>
    </>
  );
  if (!usage.data)
    return (
      <div className={cn(page, 'max-w-5xl')}>
        <PageTitle title={key.name} trail={trail} actions={actions} />
        <QueryState query={usage} loading="Loading package…" />
      </div>
    );
  const data = usage.data;
  const entries = versionEntries(data.versions, findings.data?.versions ?? []);
  const selected = search.version !== undefined ? entries.find((entry) => entry.version.text === search.version) : undefined;
  const select = (text?: string) => navigate({ search: (previous) => ({ ...previous, version: text, cursor: undefined }), replace: true });
  const checked = data.advisoriesSupported;
  const partial = checked && Number(data.securityReadableRepositories) < Number(data.usingRepositories);
  const allVersionColumns: Column<VersionEntry>[] = [
    {
      header: 'Version',
      type: 'mono',
      primary: true,
      cell: (entry) => (
        <span className="block truncate" title={entry.version.text}>
          {shortVersion(entry.version.text) || '—'}
        </span>
      ),
    },
    { header: 'Repositories', type: 'number', width: '8rem', cell: (entry) => Number(entry.version.repositories).toLocaleString('en-US') },
    {
      header: 'Advisories',
      width: '9rem',
      cell: (entry) =>
        findings.isError ? (
          <span className="text-muted-foreground">{forbidden(findings.error) ? 'No access' : 'Not loaded'}</span>
        ) : !findings.data ? null : entry.advisories.length === 0 ? (
          <span className="text-muted-foreground">—</span>
        ) : (
          <span className="inline-flex items-center gap-1.5">
            {entry.severity && <SeverityBadge severity={entry.severity} />}
            <span className="tabular">{entry.advisories.length.toLocaleString('en-US')}</span>
          </span>
        ),
    },
    {
      header: 'Upgrade to',
      width: '10rem',
      cell: (entry) => {
        const text = upgradeText(entry);
        if (!findings.data) return null;
        if (!text) return <span className="text-muted-foreground">—</span>;
        return entry.upgrade ? (
          <span
            className="block truncate font-mono text-code"
            title={`Addresses ${plural(entry.upgrade.addressedFindings, 'open finding', 'open findings')} of ${Number(entry.upgrade.openFindings).toLocaleString('en-US')}`}
          >
            {text}
          </span>
        ) : (
          <span className="text-muted-foreground">{text}</span>
        );
      },
    },
  ];
  const versionColumns = checked
    ? allVersionColumns
    : allVersionColumns.filter((column) => column.header !== 'Advisories' && column.header !== 'Upgrade to');
  return (
    <div className={cn(page, 'max-w-5xl')}>
      <PreviewScope preview={preview}>
        <PageTitle title={data.canonicalName} trail={trail} actions={actions}>
          {ecosystemNames[key.ecosystem]} package · used in {Number(data.usingRepositories).toLocaleString('en-US')} of{' '}
          {plural(data.analysedRepositories, 'analysed repository', 'analysed repositories')} ·{' '}
          {plural(entries.length, 'version', 'versions')}
        </PageTitle>
        {!checked && <p className="mb-8 text-muted-foreground">Advisories aren’t checked for {ecosystemNames[key.ecosystem]} packages.</p>}
        {entries.length === 0 ? (
          <p className="mb-8 text-muted-foreground">No analysed repository uses this package.</p>
        ) : (
          <>
            <Section
              title="Versions in use"
              actions={
                selected && (
                  <Button variant="outline" size="sm" onClick={() => select(undefined)}>
                    All versions
                  </Button>
                )
              }
            >
              <DataTable
                caption="Versions in use"
                columns={versionColumns}
                rows={entries}
                rowKey={(entry) => `${entry.version.origin}:${entry.version.text}`}
                empty={null}
                group={(entry) => entry.heading}
                onSelect={(entry) => select(entry === selected ? undefined : entry.version.text)}
                selected={(entry) => entry === selected}
                bounded
              />
            </Section>
            {checked && (
              <Section
                title={
                  selected
                    ? `Advisories affecting ${shortVersion(selected.version.text) || 'this version'}`
                    : 'Advisories affecting versions in use'
                }
                description={
                  selected && selected.version.origin !== 'Installed'
                    ? 'A constraint or workflow reference may include affected versions.'
                    : undefined
                }
              >
                {!findings.data ? (
                  <QueryState query={findings} loading="Loading advisories…" />
                ) : (
                  <DataTable
                    caption="Advisories affecting versions in use"
                    columns={affectingColumns}
                    rows={affecting(findings.data.advisories, selected?.version)}
                    rowKey={(row) => row.advisory.groupId}
                    empty={`No known advisory affects ${selected ? shortVersion(selected.version.text) || 'this version' : 'the versions in use'}.`}
                  />
                )}
              </Section>
            )}
            <Section title="Repositories">
              <PackageRepositories
                key={`${packageId}|${selected?.version.origin ?? ''}|${selected?.version.text ?? ''}`}
                pkg={{ ...key, name: data.canonicalName }}
                version={selected?.version}
                findings={checked}
                cursor={search.cursor}
                preview={preview}
                onCursor={(cursor) => navigate({ search: (previous) => ({ ...previous, cursor }) })}
              />
              {partial && (
                <p className="mt-2 text-xs text-muted-foreground">
                  Finding counts cover the {plural(data.securityReadableRepositories, 'repository', 'repositories')} where you have security
                  access, of {Number(data.usingRepositories).toLocaleString('en-US')} using this package.
                </p>
              )}
            </Section>
          </>
        )}
        {checked && <PublishedAdvisories pkg={key} />}
      </PreviewScope>
      <ReferencePreviewHost preview={preview} overlay="page" />
    </div>
  );
}

/** The advisory's title, with its classification when it is not an ordinary vulnerability; the row opens the advisory page. */
function AdvisoryTitle({ advisory }: { advisory: BrowserAdvisoryHeading }) {
  return (
    <span className="flex min-w-0 items-center gap-2">
      <ClassificationBadge classification={advisory.classification} />
      <RowLink
        to="/security/advisories/$advisoryId"
        params={{ advisoryId: advisory.advisoryId }}
        className="truncate"
        title={advisory.title ?? undefined}
      >
        {advisory.title ?? advisory.advisoryId}
      </RowLink>
    </span>
  );
}

const severityColumn = {
  header: 'Severity',
  width: '7rem',
  cell: (row: { advisory: BrowserAdvisoryHeading }) => <SeverityBadge severity={row.advisory.severity} />,
};
const idColumn = {
  header: 'ID',
  type: 'mono',
  muted: true,
  width: '12rem',
  cell: (row: { advisory: BrowserAdvisoryHeading }) => <span className="block truncate">{row.advisory.advisoryId}</span>,
} as const;

const affectingColumns: Column<BrowserPackageAffectingAdvisory>[] = [
  severityColumn,
  { header: 'Advisory', primary: true, cell: (row) => <AdvisoryTitle advisory={row.advisory} /> },
  idColumn,
  {
    header: 'Versions',
    type: 'mono',
    width: '9rem',
    cell: (row) => (
      <span className="block truncate" title={row.versions.map((key) => key.subject).join(', ')}>
        {affectedVersionsText(row.versions)}
      </span>
    ),
  },
  { header: 'Repositories', type: 'number', width: '7.5rem', cell: (row) => Number(row.repositories).toLocaleString('en-US') },
];

const publishedColumns: Column<BrowserAdvisoryRow>[] = [
  severityColumn,
  { header: 'Advisory', primary: true, cell: (row) => <AdvisoryTitle advisory={row.advisory} /> },
  idColumn,
  { header: 'Published', type: 'date', width: '7.5rem', cell: (row) => day(row.published) },
];

const publishedPage = 25;

/** Every advisory published for the package, collapsed until opened, paged with its count; each row opens the advisory page. */
function PublishedAdvisories({ pkg }: { pkg: PackageKey }) {
  const scope = useSecurityScope();
  const [open, setOpen] = useState(false);
  const filter = { ecosystem: pkg.ecosystem, package: pkg.name };
  const pager = useSectionPages(filter);
  const result = useQuery({
    ...advisoriesQuery(scope, { ...filter, limit: publishedPage, cursor: pager.cursor }),
    placeholderData: (previous) => previous,
  });
  const data = result.data;
  if (!data)
    return (
      <Section title="All published advisories" className="mt-10">
        <QueryState query={result} loading="Loading advisories…" />
      </Section>
    );
  const total = Number(data.total);
  if (total === 0) return <p className="mt-10 text-muted-foreground">No advisory is published for this package.</p>;
  return (
    <Collapsible open={open} onOpenChange={setOpen} asChild>
      <section className="mt-10 mb-8">
        <h2 className="mb-3 text-base font-semibold">
          <CollapsibleTrigger className="group inline-flex items-center gap-1.5 rounded-sm">
            <ChevronRightIcon
              className="size-4 text-muted-foreground transition-transform duration-150 group-data-[state=open]:rotate-90 motion-reduce:transition-none"
              aria-hidden="true"
            />
            All published advisories
            <span className="font-normal text-muted-foreground tabular">
              {total.toLocaleString('en-US')}
              {data.totalCapped && '+'}
            </span>
          </CollapsibleTrigger>
        </h2>
        <CollapsibleContent>
          {result.isError && <Failure error={result.error} retry={() => void result.refetch()} />}
          <DataTable
            caption="Published advisories"
            columns={publishedColumns}
            rows={data.advisories}
            rowKey={(row) => row.advisory.groupId}
            empty={null}
            footer={
              <Pager
                next={data.nextCursor ? () => pager.next(data.nextCursor!) : undefined}
                previous={pager.previous}
                first={pager.first}
                count={{ offset: pager.offset(publishedPage), rows: data.advisories.length, total, capped: data.totalCapped }}
              />
            }
          />
        </CollapsibleContent>
      </section>
    </Collapsible>
  );
}
