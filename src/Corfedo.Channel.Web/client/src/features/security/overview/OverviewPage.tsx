import type { ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import type { BrowserSecurityRepositoryCount, BrowserSecurityState } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Callout, Section } from '../../../components/Primitives';
import { DataTable, RowLink, cellLink, type Column } from '../../../components/corfedo/DataTable';
import { DetailSkeleton, RowListSkeleton, useReveal } from '../../../components/corfedo/Skeletons';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { Skeleton } from '@/components/ui/skeleton';
import { cn } from '@/lib/utils';
import { findingsQuery, overviewQuery, trendQuery } from '../data/queries';
import { advisoryToken, day, severities, plural } from '../model';
import {
  ClassificationBadge,
  CoverageLine,
  QueryState,
  SecurityFrame,
  SeverityBadge,
  StaleFeeds,
  StateBadge,
  FindingLink,
  PackageVersion,
  rowLink,
  rowList,
} from '../parts';
import { SeverityBar } from './SeverityBar';
import { defaultTrendRange, TrendChart } from './TrendChart';
import { UpgradeCandidates } from './UpgradeCandidates';
import { severityTotals } from './model';

/**
 * One overview figure: a link to the list it counts, with its definition as a tooltip. The tooltip opens below the figure and
 * closes when the pointer leaves it, so it never covers the tabs above.
 */
function Figure({
  label,
  value,
  detail,
  definition,
  tone,
  to,
  search,
}: {
  label: string;
  value: ReactNode;
  detail?: ReactNode;
  definition: string;
  tone?: 'danger';
  to: '/security/findings' | '/repositories';
  search: Record<string, string>;
}) {
  return (
    <Tooltip disableHoverableContent>
      <TooltipTrigger asChild>
        <Link
          to={to}
          search={search}
          className="grid content-start gap-0.5 bg-group px-4 py-3 transition-colors duration-150 ease-out hover:bg-accent focus-visible:-outline-offset-2"
        >
          <span className="text-muted-foreground">{label}</span>
          <span className={cn('text-2xl font-semibold tabular', tone === 'danger' && 'text-danger')}>{value}</span>
          {detail && <span className="text-xs text-muted-foreground">{detail}</span>}
        </Link>
      </TooltipTrigger>
      <TooltipContent side="bottom" sideOffset={4} className="max-w-72">
        {definition}
      </TooltipContent>
    </Tooltip>
  );
}

export function SecurityOverview() {
  const scope = useSecurityScope();
  const overview = useQuery(overviewQuery(scope));
  const malware = useQuery(findingsQuery(scope, { classification: ['Malware'], state: ['Open', 'Uncertain'], limit: 10 }));
  // The trend chart shows only below the overview's figures; its history starts loading with them. Without open findings
  // it shows once any finding has changed state, so a workspace that fixed everything keeps its history.
  const hasHistory = useQuery(trendQuery(scope, defaultTrendRange)).data?.hasHistory === true;
  const reveal = useReveal(!overview.data);
  if (!overview.data)
    return (
      <SecurityFrame page="Security">
        <QueryState query={overview} loading="Loading security overview…" skeleton={overviewSkeleton} />
      </SecurityFrame>
    );
  const data = overview.data;
  const count = (state: BrowserSecurityState) => Number(data.coverage.find((item) => item.state === state)?.repositories ?? 0);
  const scanned = count('Scanned'),
    actionsOnly = count('ActionsOnly'),
    notIndexed = count('NotIndexed');
  const analysed = scanned + actionsOnly + count('NotChecked') + count('NoDependencyFiles');
  // While the figures are being prepared every count is 0 and every list empty: the callout replaces the figures, and only the
  // coverage, the malicious packages and the trend, which are read live, show.
  const clean = Number(data.openFindings) === 0 && Number(data.uncertainFindings) === 0;
  return (
    <SecurityFrame page="Security">
      <div className={reveal}>
        {data.preparing ? (
          <Callout tone="info" title="Security figures are being prepared." className="mb-3">
            They appear here within 15 minutes.
          </Callout>
        ) : clean ? (
          <p className="mb-2 text-base">
            {scanned > 0
              ? `No known vulnerable dependencies in ${plural(scanned, 'scanned repository', 'scanned repositories')}`
              : actionsOnly > 0
                ? `No known vulnerable workflow actions in ${plural(actionsOnly, 'repository', 'repositories')}`
                : analysed > 0
                  ? 'No dependency could be checked in the analysed repositories'
                  : 'No repository has been analysed yet'}
          </p>
        ) : (
          <div className="mb-3 grid grid-cols-4 gap-px overflow-hidden rounded-lg border border-group-border bg-hairline shadow-group max-lg:grid-cols-2">
            <Figure
              label="Open findings"
              value={Number(data.openFindings).toLocaleString('en-US')}
              to="/security/findings"
              search={{}}
              detail={
                <>
                  in {plural(data.affectedRepositories, 'repository', 'repositories')}
                  {Number(data.uncertainFindings) > 0 && ` · ${Number(data.uncertainFindings).toLocaleString('en-US')} uncertain`}
                </>
              }
              definition="Known vulnerabilities in the dependencies of your latest indexed code."
            />
            <Figure
              label="Critical"
              value={Number(data.criticalFindings).toLocaleString('en-US')}
              tone={Number(data.criticalFindings) > 0 ? 'danger' : undefined}
              detail="open findings"
              to="/security/findings"
              search={{ severity: 'critical' }}
              definition="Open findings rated critical: fix these first."
            />
            <Figure
              label="Malware"
              value={Number(data.malwarePackages).toLocaleString('en-US')}
              tone={Number(data.malwarePackages) > 0 ? 'danger' : undefined}
              detail={Number(data.malwarePackages) === 1 ? 'malicious package' : 'malicious packages'}
              to="/security/findings"
              search={{ classification: 'malware', state: 'open,uncertain' }}
              definition="Dependencies that are known to be malicious."
            />
            <Figure
              label="Coverage"
              value={
                <>
                  {scanned.toLocaleString('en-US')} <span className="text-base font-normal text-muted-foreground">scanned</span>
                </>
              }
              detail={notIndexed > 0 ? `${notIndexed.toLocaleString('en-US')} not indexed` : undefined}
              to="/repositories"
              search={{}}
              definition="Repositories whose packages were checked for known vulnerabilities."
            />
          </div>
        )}
        <CoverageLine coverage={data.coverage} freshness={data.freshness} className="mb-6 text-xs" />
        <StaleFeeds freshness={data.freshness} />

        {malware.data && malware.data.findings.length > 0 && (
          <Section
            title="Malicious packages detected"
            actions={
              <Link
                to="/security/findings"
                search={{ classification: 'malware', state: 'open,uncertain' }}
                className="text-sm font-medium link"
              >
                View in findings
              </Link>
            }
          >
            <ul className={cn(rowList, 'border-danger/40')}>
              {malware.data.findings.map((item) => (
                <li key={`${item.repositoryId}.${item.findingId}`}>
                  <FindingLink finding={item} className={cn(rowLink, 'max-sm:flex-wrap')}>
                    <ClassificationBadge classification="Malware" />
                    {item.state === 'Uncertain' && <StateBadge state="Uncertain" />}
                    <PackageVersion name={item.packageName} version={item.subject} />
                    <span className="text-muted-foreground max-sm:hidden">{item.advisory.advisoryId}</span>
                    <span className="ml-auto truncate">{item.repositoryName}</span>
                  </FindingLink>
                </li>
              ))}
            </ul>
          </Section>
        )}

        {!clean && (
          <Section title="Severity of open findings">
            <SeverityBar severities={data.severities} directness={data.directness} />
          </Section>
        )}

        {(!clean || hasHistory) && (
          <div className={cn('grid gap-x-8', !clean && 'xl:grid-cols-2')}>
            {!clean && (
              <Section title="Upgrade candidates">
                <UpgradeCandidates candidates={data.upgradeCandidates} pending={data.upgradeCandidatesPending} />
              </Section>
            )}
            <Section title="Open findings by week">
              <TrendChart />
            </Section>
          </div>
        )}

        {data.needsAttention.length > 0 && (
          <Section
            title="Needs attention"
            actions={
              <Link to="/security/findings" search={{}} className="text-sm font-medium link">
                View all findings
              </Link>
            }
          >
            <ul className={rowList}>
              {data.needsAttention.map((group) => (
                <li key={`${group.advisory.groupId}|${group.subject}`}>
                  <Link
                    to="/security/findings"
                    search={{ advisory: group.advisory.advisoryId }}
                    className={cn(rowLink, 'max-sm:flex-wrap')}
                  >
                    <span className="w-20 shrink-0">
                      <SeverityBadge severity={group.severity} />
                    </span>
                    <span className="grid min-w-0 flex-1 gap-0.5">
                      <span className="truncate">{group.advisory.title ?? group.advisory.advisoryId}</span>
                      <span className="flex flex-wrap items-center gap-x-2 text-xs text-muted-foreground">
                        <span className="font-mono">{group.advisory.advisoryId}</span>
                        <PackageVersion name={group.packageName} version={group.subject} fixed={group.fixedVersions} />
                      </span>
                    </span>
                    <span className="shrink-0 text-muted-foreground tabular">
                      {plural(group.repositories, 'repository', 'repositories')}
                    </span>
                  </Link>
                </li>
              ))}
            </ul>
          </Section>
        )}

        {data.mostAffectedRepositories.length > 0 && (
          <Section title="Open findings by repository">
            <DataTable
              caption="Open findings by repository"
              columns={repositoryColumns}
              rows={data.mostAffectedRepositories}
              rowKey={(row) => row.repositoryId}
              empty={null}
            />
          </Section>
        )}

        {data.recentAdvisories.length > 0 && (
          <Section title="Recent advisories affecting this workspace">
            <ul className={rowList}>
              {data.recentAdvisories.map((item) => (
                <li key={item.advisory.groupId}>
                  <Link to="/security/advisories" search={{ preview: advisoryToken(item.advisory.advisoryId) }} className={rowLink}>
                    <SeverityBadge severity={item.advisory.severity} />
                    <span className="min-w-0 flex-1 truncate">{item.advisory.title ?? item.advisory.advisoryId}</span>
                    <span className="shrink-0 text-xs text-muted-foreground tabular">
                      {day(item.published)} · {Number(item.openFindings).toLocaleString('en-US')} open
                    </span>
                  </Link>
                </li>
              ))}
            </ul>
          </Section>
        )}
      </div>
    </SecurityFrame>
  );
}

/** The overview while it loads: the figures, the coverage line and the lists of sections below them. */
const overviewSkeleton = (
  <>
    <DetailSkeleton tiles={4} className="mb-3" />
    <Skeleton className="mb-9 h-2.5 w-72 max-w-full" />
    <div className="grid gap-x-8 xl:grid-cols-2">
      {[0, 1].map((index) => (
        <div key={index} className="mb-8 grid gap-4">
          <Skeleton className="h-3.5 w-40" />
          <RowListSkeleton rows={4} />
        </div>
      ))}
    </div>
  </>
);

/** The most affected repositories: the name opens the repository's findings, and each count the findings of that severity. */
const repositoryColumns: Column<BrowserSecurityRepositoryCount>[] = [
  {
    header: 'Repository',
    type: 'mono',
    primary: true,
    maxWidth: 'md',
    cell: (row) => (
      <RowLink to="/security/findings" search={{ repository: row.repositoryId }}>
        {row.name}
      </RowLink>
    ),
  },
  {
    header: 'Open',
    type: 'number',
    cell: (row) => <span className="font-semibold">{Number(row.openFindings).toLocaleString('en-US')}</span>,
  },
  ...severities.map((severity): Column<BrowserSecurityRepositoryCount> => ({
    header: severity,
    type: 'number',
    cell: (row) => {
      const findings = severityTotals(row.severities).find((item) => item.severity === severity)!.findings;
      return findings === 0 ? (
        <span className="text-muted-foreground">
          <span aria-hidden="true">—</span>
          <span className="sr-only">0</span>
        </span>
      ) : (
        <Link
          to="/security/findings"
          search={{ repository: row.repositoryId, severity: severity.toLowerCase() }}
          className={cellLink}
          aria-label={`${findings.toLocaleString('en-US')} ${severity.toLowerCase()} in ${row.name}`}
        >
          {findings.toLocaleString('en-US')}
        </Link>
      );
    },
  })),
];
