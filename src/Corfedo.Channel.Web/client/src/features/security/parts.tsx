import type { ReactNode } from 'react';
import { Link, useParams } from '@tanstack/react-router';
import {
  AlertTriangleIcon,
  ArrowRightIcon,
  BugIcon,
  CheckCircle2Icon,
  CircleDashedIcon,
  CircleDotIcon,
  CircleHelpIcon,
  CircleSlashIcon,
  InfoIcon,
  LockIcon,
  OctagonAlertIcon,
  SkullIcon,
  TriangleAlertIcon,
} from 'lucide-react';
import type {
  BrowserAdvisoryFreshness,
  BrowserFindingState,
  BrowserSecurityClassification,
  BrowserSecuritySeverity,
  BrowserSecurityState,
  BrowserSecurityStateCount,
  BrowserWeaknessCatalogue,
  BrowserDependencySpecification,
} from '../../api/generated';
import { Failure, Loading, PageTitle, routeTab, routeTabs } from '../../components/Primitives';
import { ShortPath } from '../../components/corfedo/Evidence';
import { PreviewLink, usePreviewOpener } from '../../components/corfedo/PreviewHost';
import { PreviewAction } from '../../components/corfedo/PreviewPanel';
import { ago } from '../../lib/time';
import { Badge } from '@/components/ui/badge';
import { cn } from '@/lib/utils';
import { forbidden } from './data/queries';
import {
  advisoryToken,
  cweCopyright,
  cweTermsUrl,
  day,
  displaySeverity,
  fileToken,
  findingToken,
  type FindingKey,
  type Severity,
} from './model';

const severityStyle: Record<
  Severity,
  { variant: 'danger' | 'warning' | 'info' | 'outline' | 'default'; icon: ReactNode; className?: string }
> = {
  Critical: { variant: 'danger', icon: <OctagonAlertIcon /> },
  High: { variant: 'outline', icon: <TriangleAlertIcon />, className: 'border-danger/40 text-danger' },
  Medium: { variant: 'warning', icon: <AlertTriangleIcon /> },
  Low: { variant: 'info', icon: <InfoIcon /> },
  None: { variant: 'default', icon: <CircleDashedIcon /> },
  Unknown: { variant: 'default', icon: <CircleHelpIcon /> },
};

/** Severity with icon and label; Unknown and None are labelled, never folded into another value. NotCalculated reads as Unknown. */
export function SeverityBadge({ severity }: { severity: BrowserSecuritySeverity }) {
  const shown = displaySeverity(severity),
    style = severityStyle[shown];
  return (
    <Badge variant={style.variant} className={style.className}>
      {style.icon}
      {shown}
    </Badge>
  );
}

/** Classification is shown only when it is not an ordinary vulnerability. */
export function ClassificationBadge({ classification }: { classification: BrowserSecurityClassification }) {
  if (classification === 'Vulnerability') return null;
  return classification === 'Malware' ? (
    <Badge variant="danger">
      <SkullIcon />
      Malware
    </Badge>
  ) : (
    <Badge variant="outline">
      <BugIcon />
      Withdrawn
    </Badge>
  );
}

const stateStyle: Record<BrowserFindingState, { variant: 'danger' | 'warning' | 'success' | 'default'; icon: ReactNode }> = {
  Open: { variant: 'default', icon: <CircleDotIcon className="text-danger" /> },
  Uncertain: { variant: 'warning', icon: <CircleHelpIcon /> },
  Dismissed: { variant: 'default', icon: <CircleSlashIcon /> },
  Resolved: { variant: 'success', icon: <CheckCircle2Icon /> },
};

export function StateBadge({ state }: { state: BrowserFindingState }) {
  return (
    <Badge variant={stateStyle[state].variant}>
      {stateStyle[state].icon}
      {state}
    </Badge>
  );
}

export const coverageLabels: Record<BrowserSecurityState, string> = {
  Scanned: 'scanned',
  ActionsOnly: 'workflow actions only',
  NotChecked: 'not checked',
  NoDependencyFiles: 'no dependency files',
  Pending: 'analysis pending',
  Failed: 'failed',
  Disabled: 'disabled',
  NotIndexed: 'not indexed',
};
const coverageOrder: BrowserSecurityState[] = [
  'Scanned',
  'ActionsOnly',
  'NotChecked',
  'NoDependencyFiles',
  'Pending',
  'Failed',
  'Disabled',
  'NotIndexed',
];

/**
 * The coverage line: repository counts per security state and advisory freshness, stated once per view. The counts are plain
 * text until the repository directory can filter by security state.
 */
export function CoverageLine({
  coverage,
  freshness,
  className,
}: {
  coverage: BrowserSecurityStateCount[];
  freshness: BrowserAdvisoryFreshness;
  className?: string;
}) {
  const counts = coverageOrder.flatMap((state) => {
    const count = Number(coverage.find((item) => item.state === state)?.repositories ?? 0);
    return count > 0 ? [[state, count] as const] : [];
  });
  return (
    <p className={cn('flex flex-wrap items-center gap-x-1.5 text-muted-foreground', className)}>
      <span>Coverage:</span>
      {counts.length === 0 ? (
        <span>no repositories</span>
      ) : (
        counts.map(([state, count], index) => (
          <span key={state}>
            <span className="text-foreground tabular">
              {count} {coverageLabels[state]}
            </span>
            {index < counts.length - 1 && ' ·'}
          </span>
        ))
      )}
      <span aria-hidden="true">·</span>
      <span>
        {freshness.oldestCompletedAt ? `Advisory data updated ${ago(freshness.oldestCompletedAt)}` : 'Advisory data not imported yet'}
      </span>
    </p>
  );
}

/** The feeds whose advisory data warrants a warning, stated once in one callout. */
export function StaleFeeds({ freshness }: { freshness: BrowserAdvisoryFreshness }) {
  const stale = freshness.feeds.filter((feed) => feed.warning);
  if (stale.length === 0) return null;
  return (
    <div role="status" className="mb-8 flex items-center gap-2 rounded-lg bg-warning-container px-3 py-2 text-warning">
      <TriangleAlertIcon className="size-4 shrink-0" aria-hidden="true" />
      <span className="text-foreground">
        {stale
          .map((feed) =>
            feed.lastCompletedAt
              ? `${feed.feed} advisories last updated ${ago(feed.lastCompletedAt)}`
              : feed.health === 'Disabled'
                ? `${feed.feed} advisories are disabled`
                : `${feed.feed} advisories are not imported yet`,
          )
          .join('; ')}
        . Findings for these ecosystems may miss recent advisories.
      </span>
    </div>
  );
}

/**
 * The forbidden state: the actor lacks the permission this page or section needs. Reveals nothing about the resource.
 * Security shows in the sidebar for every member, so the state says who can grant access.
 */
export function Forbidden({ className }: { className?: string }) {
  return (
    <p className={cn('flex items-center gap-2 py-3 text-muted-foreground', className)}>
      <LockIcon className="size-4 shrink-0" aria-hidden="true" />
      You do not have access. Ask a workspace administrator to grant it.
    </p>
  );
}

/** Loading (with `skeleton`, the content's shape), forbidden or failed state of a query whose data is not available; null once data is present. */
export function QueryState({
  query,
  loading,
  skeleton,
  className,
}: {
  query: { isPending: boolean; isError: boolean; error: unknown; refetch: () => unknown };
  loading: string;
  skeleton?: ReactNode;
  className?: string;
}) {
  if (query.isError)
    return forbidden(query.error) ? (
      <Forbidden className={className} />
    ) : (
      <Failure className={className} error={query.error} retry={() => void query.refetch()} />
    );
  if (query.isPending)
    return (
      <Loading skeleton={skeleton} className={className}>
        {loading}
      </Loading>
    );
  return null;
}

/** MITRE's required attribution wherever CWE names or summaries appear. */
export function CweAttribution({ catalogue }: { catalogue?: BrowserWeaknessCatalogue | null }) {
  return (
    <p className="text-xs text-muted-foreground">
      {cweCopyright}
      {catalogue && ` (CWE ${catalogue.version}, ${day(catalogue.released)})`}.{' '}
      <a href={cweTermsUrl} target="_blank" rel="noreferrer noopener" className="link">
        Terms of use
      </a>
    </p>
  );
}

/** A label and value row of a definition list (finding detail, advisory facts, preview). */
export function Field({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="grid grid-cols-[8.5rem_minmax(0,1fr)] gap-3 py-1.5 max-sm:grid-cols-1 max-sm:gap-0.5">
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="min-w-0">{children}</dd>
    </div>
  );
}

/**
 * The frame of every security section page: one scrolling column with the same header and tabs, and the preview panel
 * floating over its right side, so opening an item never reflows the list. Switching tabs keeps the header, tabs and
 * content edge in place.
 */
export function SecurityFrame({ page: title, preview, children }: { page: string; preview?: ReactNode; children: ReactNode }) {
  return (
    <div data-page-fill className="relative flex h-full min-h-0 overflow-hidden">
      <div className="relative min-w-0 flex-1 overflow-y-auto [scrollbar-gutter:stable]">
        <div className="mx-auto w-full max-w-7xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">
          <PageTitle title="Security" page={title} />
          <SecurityTabs />
          {children}
        </div>
      </div>
      {preview}
    </div>
  );
}

/** Underlined route tabs for the security section; Packages stays active on every package page. */
export function SecurityTabs({ className }: { className?: string }) {
  return (
    <nav aria-label="Security" className={cn(routeTabs, 'mb-6', className)}>
      <Link to="/security" activeOptions={{ exact: true }} className={routeTab}>
        Overview
      </Link>
      <Link to="/security/findings" className={routeTab}>
        Findings
      </Link>
      <Link to="/security/advisories" className={routeTab}>
        Advisories
      </Link>
      <Link to="/security/packages" search={{}} activeOptions={{ includeSearch: false }} className={routeTab}>
        Packages
      </Link>
    </nav>
  );
}

export const mono = 'font-mono text-code';

/** A repository file's path, opening the file at the commit in the preview when the actor can read the repository's code. */
export function RepositoryFile({
  repositoryId,
  path,
  commit,
  readable,
}: {
  repositoryId: string;
  path: string;
  commit?: string;
  readable: boolean;
}) {
  const token = fileToken(repositoryId, path, commit, readable);
  return token ? (
    <PreviewLink token={token} className="flex min-w-0 hover:underline" title="Open the file">
      <ShortPath path={path} />
    </PreviewLink>
  ) : (
    <ShortPath path={path} />
  );
}

/**
 * What a declaration's file states beyond its written constraint, after it on one line: the version another file supplies and
 * where ("version 8.0.1, from Directory.Packages.props"), and the condition as the file writes it. `file` renders the supplying file.
 */
export function DeclarationSpecification({
  specification,
  file,
}: {
  specification: BrowserDependencySpecification;
  file: (path: string) => ReactNode;
}) {
  const supplied = specification.supplied;
  return (
    <>
      {supplied && (
        <span className="inline-flex min-w-0 items-center gap-1 text-xs text-muted-foreground">
          version <span className={mono}>{supplied.value}</span>, from
          {supplied.property && (
            <>
              <span className={mono}>{supplied.property}</span> in
            </>
          )}
          {file(supplied.path)}
        </span>
      )}
      {specification.condition && (
        <span className="inline-flex min-w-0 items-center gap-1 text-xs text-muted-foreground">
          condition <span className={mono}>{specification.condition}</span>
        </span>
      )}
    </>
  );
}

export const page = 'mx-auto w-full max-w-7xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6';
export const rowList = 'surface-group divide-y divide-hairline overflow-hidden';
export const rowLink =
  'flex min-h-9 items-center gap-3 px-3 py-1.5 transition-colors duration-150 ease-out hover:bg-accent focus-visible:-outline-offset-2';

/** Package name, installed version and fixed version when the advisory provides one. */
export function PackageVersion({ name, version, fixed }: { name: string; version: string; fixed?: string[] }) {
  return (
    <span className={cn(mono, 'inline-flex min-w-0 flex-wrap items-center gap-x-1.5')}>
      <span className="truncate">{name}</span>
      <span className="text-muted-foreground">{version}</span>
      {fixed && fixed.length > 0 && (
        <span className="inline-flex items-center gap-1 font-sans text-xs text-muted-foreground">
          <ArrowRightIcon className="size-3" aria-hidden="true" />
          fixed {fixed.join(', ')}
        </span>
      )}
    </span>
  );
}

/** A link to a finding's page by its repository and finding IDs; inside the preview it shows the finding in the panel. */
export function FindingLink({ finding, className, children }: { finding: FindingKey; className?: string; children: ReactNode }) {
  if (usePreviewOpener()?.inPanel)
    return (
      <PreviewLink token={findingToken(finding)} className={className}>
        {children}
      </PreviewLink>
    );
  return (
    <Link
      to="/security/findings/$repositoryId/$findingId"
      params={{ repositoryId: finding.repositoryId, findingId: finding.findingId }}
      className={className}
    >
      {children}
    </Link>
  );
}

/** An Open … page action of a preview: a link to the page, which the browser can also open in a new tab. */
export function OpenPage({ label, children }: { label: string; children: ReactNode }) {
  return (
    <PreviewAction label={label} asChild>
      {children}
    </PreviewAction>
  );
}

/** A link to an advisory's page; inside the preview it shows the advisory in the panel. */
export function AdvisoryLink({ id, className, children }: { id: string; className?: string; children: ReactNode }) {
  if (usePreviewOpener()?.inPanel)
    return (
      <PreviewLink token={advisoryToken(id)} className={className}>
        {children}
      </PreviewLink>
    );
  return (
    <Link to="/security/advisories/$advisoryId" params={{ advisoryId: id }} className={className}>
      {children}
    </Link>
  );
}
