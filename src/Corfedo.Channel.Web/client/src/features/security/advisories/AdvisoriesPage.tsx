import { useQuery } from '@tanstack/react-query';
import { useNavigate, useSearch } from '@tanstack/react-router';
import { GaugeIcon, ShieldCheckIcon } from 'lucide-react';
import type { BrowserAdvisoryRow } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { DataTable, type Column } from '../../../components/corfedo/DataTable';
import { Pager, useCursorTrail } from '../../../components/corfedo/Pager';
import { usePreview } from '../../../components/corfedo/PreviewHost';
import { FilterBar, type ActiveFilter, type FilterDefinition } from '../../../components/corfedo/FilterBar';
import { cn } from '@/lib/utils';
import { advisoriesQuery } from '../data/queries';
import { advisoryToken, day, severityFilter, type Severity, capitalize, severityOptions } from '../model';
import { ClassificationBadge, QueryState, SecurityFrame, SeverityBadge } from '../parts';
import type { AdvisoriesSearch } from '../search';
import { ReferencePreviewHost } from '../../references/ReferencePreview';

const advisoryFilters: FilterDefinition[] = [
  { key: 'severity', label: 'Severity', icon: <GaugeIcon />, multiple: true, options: severityOptions },
  { key: 'affects', label: 'Affects', icon: <ShieldCheckIcon />, options: [{ value: 'workspace', label: 'This workspace' }] },
];

const advisoryColumns: Column<BrowserAdvisoryRow>[] = [
  {
    header: 'Severity',
    cell: (row) => (
      <span className="flex gap-1">
        <SeverityBadge severity={row.advisory.severity} />
        <ClassificationBadge classification={row.advisory.classification} />
      </span>
    ),
  },
  {
    header: 'Advisory',
    primary: true,
    maxWidth: 'lg',
    cell: (row) => (
      <>
        {row.advisory.title ?? row.advisory.advisoryId}
        <span className="block font-mono text-xs text-muted-foreground">{[row.advisory.advisoryId, ...row.aliases].join(' · ')}</span>
      </>
    ),
  },
  { header: 'Published', type: 'date', cell: (row) => day(row.published) },
  { header: 'Modified', type: 'date', narrow: 'hide', cell: (row) => day(row.modified) },
  {
    header: 'Repositories',
    type: 'number',
    cell: (row) => (
      <span className={cn(Number(row.affectedRepositories) === 0 && 'text-muted-foreground')}>
        {Number(row.affectedRepositories).toLocaleString('en-US')}
      </span>
    ),
  },
];

export function AdvisoryDirectory() {
  const scope = useSecurityScope();
  const search = useSearch({ from: '/workspace/security/advisories' }) as AdvisoriesSearch;
  const navigate = useNavigate({ from: '/security/advisories' });
  const go = (next: Partial<AdvisoriesSearch>, replace = false) => navigate({ search: (previous) => ({ ...previous, ...next }), replace });
  const filters: ActiveFilter[] = [
    ...(search.severity?.split(',') ?? []).map((value) => ({ key: 'severity', value })),
    ...(search.affected ? [{ key: 'affects', value: 'workspace' }] : []),
  ];
  const filter = {
    q: search.q?.trim() || undefined,
    severity: search.severity?.split(',').flatMap((value) => severityFilter(capitalize<Severity>(value))),
    affected: search.affected === '1' || undefined,
  };
  const result = useQuery({ ...advisoriesQuery(scope, { ...filter, cursor: search.cursor }), placeholderData: (previous) => previous });
  const pager = useCursorTrail(search.cursor, filter, (cursor) => go({ cursor }));
  const preview = usePreview(search.preview);
  const selected = preview.origin?.startsWith('advisory.') ? preview.origin.slice(9) : undefined;
  return (
    <SecurityFrame page="Advisories" preview={<ReferencePreviewHost preview={preview} />}>
      <DataTable
        caption="Advisories"
        columns={advisoryColumns}
        rows={result.data?.advisories}
        rowKey={(row) => row.advisory.groupId}
        pending={<QueryState query={result} loading="Loading advisories…" />}
        empty="No advisories match this search."
        onSelect={(row) => preview.start(advisoryToken(row.advisory.advisoryId))}
        selected={(row) => row.advisory.advisoryId === selected}
        toolbar={
          <FilterBar
            label="Search advisories"
            definitions={advisoryFilters}
            filters={filters}
            placeholder="Search by GHSA, CVE, package or title"
            onFiltersChange={(next) =>
              go({
                severity:
                  next
                    .filter((item) => item.key === 'severity')
                    .map((item) => item.value)
                    .join(',') || undefined,
                affected: next.some((item) => item.key === 'affects') ? '1' : undefined,
                cursor: undefined,
              })
            }
            text={search.q}
            onText={(q) => go({ q, cursor: undefined })}
          />
        }
        footer={
          result.data && (
            <Pager
              next={result.data.nextCursor ? () => pager.next(result.data!.nextCursor!) : undefined}
              previous={pager.previous}
              first={pager.first}
              count={{
                offset: pager.offset(50),
                rows: result.data.advisories.length,
                total: Number(result.data.total),
                capped: result.data.totalCapped,
              }}
            />
          )
        }
      />
    </SecurityFrame>
  );
}
