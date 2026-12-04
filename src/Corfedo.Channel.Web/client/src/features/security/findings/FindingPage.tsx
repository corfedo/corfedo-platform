import { useLayoutEffect, useRef, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link, useParams, useSearch } from '@tanstack/react-router';
import {
  ArrowRightIcon,
  ArrowUpRightIcon,
  ChevronRightIcon,
  CircleCheckIcon,
  CircleDotIcon,
  CircleSlashIcon,
  EllipsisIcon,
  HistoryIcon,
  ShieldAlertIcon,
} from 'lucide-react';
import type { BrowserAdvisory, BrowserSecurityFinding, BrowserSecurityFindingDetail } from '../../../api/generated';
import { BrowserError } from '../../../api/http';
import { useSecurityScope } from '../../../app/context';
import { PageTitle, Section } from '../../../components/Primitives';
import { PreviewScope, usePreview, type PanelControls } from '../../../components/corfedo/PreviewHost';
import { PreviewPanel } from '../../../components/corfedo/PreviewPanel';
import { SourcePath } from '../../../components/corfedo/Evidence';
import { Markdown } from '../../../components/corfedo/Markdown';
import { AskCorfedo, AskCorfedoAction } from '../../../components/corfedo/AskCorfedo';
import { Button } from '@/components/ui/button';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';
import { cn } from '@/lib/utils';
import { advisoryQuery, findingQuery } from '../data/queries';
import {
  attributionName,
  day,
  describingMember,
  findingReference,
  entriesAffectedText,
  findingTimeline,
  fixAdvice,
  memberText,
  dependencyToken,
  resolutionText,
  usageOrigin,
  uncertainText,
  declaredText,
  type FindingKey,
  type TimelineEntry,
  plural,
} from '../model';
import {
  ClassificationBadge,
  DeclarationSpecification,
  Field,
  QueryState,
  RepositoryFile,
  SeverityBadge,
  StateBadge,
  mono,
  AdvisoryLink,
  FindingLink,
  OpenPage,
  PackageVersion,
  page,
  rowLink,
  rowList,
} from '../parts';
import type { DetailSearch } from '../search';
import { formatDateTime } from '../../../lib/time';
import { ReferencePreviewHost } from '../../references/ReferencePreview';
import { repositoryParam } from '../../repositories/address';
import { AdvisoryFacts, Facts, References } from '../advisories/AdvisoryFacts';
import { TriageItems, TriageState, useTriage } from './Triage';
import { NotFound } from '../../../components/corfedo/NotFound';

function FixText({ finding }: { finding: BrowserSecurityFinding }) {
  const advice = fixAdvice(finding.fixedVersions, finding.advisory.classification);
  return advice.kind === 'upgrade' ? (
    <>
      Upgrade to <span className={mono}>{advice.version}</span>
    </>
  ) : // An uncertain finding may not concern the version in use, so the advice starts with checking it.
  advice.kind === 'remove' ? (
    finding.state === 'Uncertain' ? (
      'Check which version you use. Remove the package if it is affected, or dismiss the finding'
    ) : (
      'Remove the package. No fixed version applies'
    )
  ) : (
    <span className="text-muted-foreground">No fixed version published</span>
  );
}

/** The repository's Dependencies tab with a finding's package and version selected and its path expanded. */
function dependencyLink(finding: BrowserSecurityFinding) {
  return {
    to: '/repositories/$repository/dependencies' as const,
    params: { repository: repositoryParam({ repositoryId: finding.repositoryId, name: finding.repositoryName }) },
    search: {
      preview: dependencyToken({
        repositoryId: finding.repositoryId,
        path: finding.manifestPath,
        ecosystem: finding.ecosystem,
        name: finding.packageName,
        origin: usageOrigin(finding.origin),
        text: finding.subject,
      }),
    },
  };
}

/**
 * Why the repository is considered affected: where the dependency is declared and, for an installed version, the lockfile that
 * resolves it, the evidenced path, the affected versions, the fix and, only when uncertain, the reason. Declaring and resolving files
 * open in the preview at the commit of the evidence. Shared by the finding page and its preview.
 */
function FindingFacts({ detail }: { detail: BrowserSecurityFindingDetail }) {
  const finding = detail.finding;
  const step = (name: string, version: string, first: boolean, last: boolean) => (
    <span className="inline-flex items-center gap-1">
      {!first && <ArrowRightIcon className="size-3 text-muted-foreground" aria-hidden="true" />}
      <span className={cn(mono, last ? 'font-medium' : 'text-muted-foreground')}>
        {name}
        {version && ` ${version}`}
      </span>
    </span>
  );
  const steps = detail.path?.steps ?? [];
  const affected = entriesAffectedText(detail.matches);
  const file = (path: string) => (
    <RepositoryFile
      repositoryId={finding.repositoryId}
      path={path}
      commit={detail.evidenceCommit ?? undefined}
      readable={detail.codeReadable}
    />
  );
  const installed = finding.origin === 'Installed';
  const show = (
    <Button asChild variant="ghost" size="sm" className="ml-auto shrink-0">
      <Link {...dependencyLink(finding)}>Show in dependencies</Link>
    </Button>
  );
  // A declared subject has no lockfile or chain, so its declaration row also holds what kind of declaration it is and Show in dependencies.
  return (
    <dl className="divide-y">
      <Field label="Declared in">
        <span className="flex items-start gap-2">
          <span className="grid min-w-0 flex-1 gap-1">
            {detail.declarations.length ? (
              <ul className="grid gap-1">
                {detail.declarations.map((declaration) => (
                  <li
                    key={`${declaration.path}|${declaration.name}|${declaration.constraint}`}
                    className="flex min-w-0 flex-wrap items-center gap-x-2"
                  >
                    {file(declaration.path)}
                    <span className={mono}>
                      {declaration.name}
                      {declaration.constraint && ` ${declaration.constraint}`}
                    </span>
                    <DeclarationSpecification specification={declaration.specification} file={file} />
                    {declaration.introducesTransitive && (
                      <span className="text-xs text-muted-foreground">brings in {finding.packageName}</span>
                    )}
                  </li>
                ))}
              </ul>
            ) : (
              <span className="text-muted-foreground">Not known</span>
            )}
            {!installed && (
              <span className="text-xs text-muted-foreground">{finding.origin === 'ActionTag' ? 'Workflow reference' : declaredText}</span>
            )}
          </span>
          {!installed && show}
        </span>
      </Field>
      {installed && <Field label="Resolved in">{file(finding.manifestPath)}</Field>}
      {installed && (
        <Field label="Path">
          <span className="flex flex-wrap items-center gap-x-1 gap-y-1">
            {steps.length
              ? steps.map((entry, index) => (
                  <span key={index}>{step(entry.name, entry.version, index === 0, index === steps.length - 1)}</span>
                ))
              : step(finding.packageName, finding.subject, true, true)}
            {show}
          </span>
          {detail.path && Number(detail.path.otherPaths) > 0 && (
            <span className="text-xs text-muted-foreground">and {plural(detail.path.otherPaths, 'other path', 'other paths')}</span>
          )}
          {!detail.path && <span className="block text-xs text-muted-foreground">Dependency path not available</span>}
        </Field>
      )}
      {affected && (
        <Field label="Affected">
          <span className={mono}>{affected}</span>
        </Field>
      )}
      <Field label="Fix">
        <FixText finding={finding} />
      </Field>
      {finding.state === 'Uncertain' && detail.uncertainReason && (
        <Field label="Uncertain">
          <span className="text-warning">{uncertainText(detail.uncertainReason, finding.subject)}</span>
        </Field>
      )}
    </dl>
  );
}

/** The advisory text as a finding needs it: collapsed past four lines, with its references and the advisory page link. */
function AdvisorySummary({ advisory, others }: { advisory: BrowserAdvisory; others?: ReactNode }) {
  const [expanded, setExpanded] = useState(false);
  const [clamped, setClamped] = useState(false);
  const description = useRef<HTMLDivElement>(null);
  const member = describingMember(advisory);
  const text = memberText(member);
  useLayoutEffect(() => {
    const element = description.current;
    if (element && !expanded) setClamped(element.scrollHeight > element.clientHeight);
  }, [text, expanded]);
  const all = member?.references.map((reference) => reference.url) ?? [];
  const references = expanded ? all : all.slice(0, 3);
  return (
    <div className="grid gap-3">
      {text ? (
        <div ref={description} className={cn('max-w-[75ch]', !expanded && 'line-clamp-4')}>
          <Markdown text={text} size="sm" />
        </div>
      ) : (
        <p className="text-muted-foreground">The advisory publishes no description.</p>
      )}
      {references.length > 0 && <References urls={references} />}
      {(clamped || expanded || all.length > 3) && (
        <button type="button" onClick={() => setExpanded(!expanded)} className="justify-self-start text-sm font-medium link">
          {expanded ? 'Show less' : 'Show more'}
        </button>
      )}
      {others !== undefined && (
        <Link
          to="/security/advisories/$advisoryId"
          params={{ advisoryId: advisory.advisory.advisoryId }}
          className="inline-flex items-center gap-1 justify-self-start text-sm font-medium link"
        >
          {others}
          <ArrowRightIcon className="size-3.5" aria-hidden="true" />
        </Link>
      )}
    </div>
  );
}

/** "Also affects N other repositories": the advisory's affected repositories other than this one, "more than" when truncated. */
function otherRepositories(advisory: BrowserAdvisory, repositoryId: string) {
  const others = advisory.affectedInWorkspace.filter((item) => item.repositoryId !== repositoryId).length;
  if (others === 0 && !advisory.affectedTruncated) return 'Advisory page';
  return `Also affects ${advisory.affectedTruncated ? 'more than ' : ''}${plural(others, 'other repository', 'other repositories')}`;
}

/** Badges, advisory ID, detection date and any evidence fallback: the line under a finding's title. */
function FindingMeta({ detail }: { detail: BrowserSecurityFindingDetail }) {
  const finding = detail.finding;
  return (
    <span className="flex flex-wrap items-center gap-2">
      <SeverityBadge severity={finding.severity} />
      <ClassificationBadge classification={finding.advisory.classification} />
      <StateBadge state={finding.state} />
      <span className="text-muted-foreground">·</span>
      <AdvisoryLink id={finding.advisory.advisoryId} className="font-mono text-code link">
        {finding.advisory.advisoryId}
      </AdvisoryLink>
      <span className="text-muted-foreground">· detected {day(finding.firstDetectedAt)}</span>
      {detail.coverageState === 'Failed' && (
        <span className="text-warning">· Analysis failed · Using evidence from {day(detail.evaluatedAt ?? detail.lastSeenAt)}</span>
      )}
      {detail.coverageState === 'Disabled' && (
        <span className="text-muted-foreground">
          · Analysis disabled · Last evidence from {day(detail.evaluatedAt ?? detail.lastSeenAt)}
        </span>
      )}
    </span>
  );
}

export function FindingPage() {
  const scope = useSecurityScope();
  const key = useParams({ from: '/workspace/security/findings/$repositoryId/$findingId' });
  const search = useSearch({ from: '/workspace/security/findings/$repositoryId/$findingId' }) as DetailSearch;
  const preview = usePreview(search.preview);
  const query = useQuery(findingQuery(scope, key));
  const advisory = useQuery({ ...advisoryQuery(scope, query.data?.finding.advisory.advisoryId ?? ''), enabled: !!query.data });
  const triage = useTriage(key, query);
  const trail = (
    <Link to="/security/findings" search={{}} className="hover:underline">
      Findings
    </Link>
  );
  if (query.error instanceof BrowserError && query.error.status === 404)
    return (
      <NotFound
        title="Finding not found"
        action={
          <Link to="/security/findings" search={{}}>
            All findings
          </Link>
        }
      >
        It doesn’t exist in this workspace, or you don’t have access to it.
      </NotFound>
    );
  if (!query.data)
    return (
      <div className={cn(page, 'max-w-5xl')}>
        <PageTitle title="Finding" trail={trail} />
        <QueryState query={query} loading="Loading finding…" />
      </div>
    );
  const detail = query.data,
    finding = detail.finding;
  return (
    <div className={cn(page, 'max-w-5xl')}>
      <PreviewScope preview={preview}>
        <PageTitle
          title={finding.advisory.title ?? finding.advisory.advisoryId}
          page={`${finding.advisory.advisoryId} · ${finding.repositoryName}`}
          trail={
            <>
              {trail}
              <ChevronRightIcon className="mx-1 inline size-3.5 align-[-0.15em]" aria-hidden="true" />
              <Link to="/security/findings" search={{ repository: finding.repositoryId }} className="font-mono text-code hover:underline">
                {finding.repositoryName}
              </Link>
            </>
          }
          actions={
            <>
              <AskCorfedo reference={findingReference(finding)} description="Ask about this finding in a new conversation" />
              <DropdownMenu>
                <DropdownMenuTrigger asChild>
                  <Button variant="outline" size="icon" aria-label="More actions">
                    <EllipsisIcon />
                  </Button>
                </DropdownMenuTrigger>
                <DropdownMenuContent align="end">
                  <DropdownMenuItem asChild>
                    <Link to="/security/advisories/$advisoryId" params={{ advisoryId: finding.advisory.advisoryId }}>
                      Open advisory page
                    </Link>
                  </DropdownMenuItem>
                  <TriageItems triage={triage} />
                </DropdownMenuContent>
              </DropdownMenu>
            </>
          }
        >
          <FindingMeta detail={detail} />
        </PageTitle>
        <TriageState triage={triage} detail={detail} className="mt-4" />
        <div className="mt-6 grid gap-8 lg:grid-cols-[minmax(0,1fr)_18rem]">
          <div className="min-w-0">
            <div className="mb-8">
              <FindingFacts detail={detail} />
            </div>
            <Section title="Advisory">
              {advisory.data ? (
                <AdvisorySummary advisory={advisory.data} others={otherRepositories(advisory.data, finding.repositoryId)} />
              ) : (
                <QueryState query={advisory} loading="Loading advisory…" />
              )}
            </Section>
            {detail.relatedFindings.length > 0 && (
              <Section title="Other instances in this repository">
                <ul className={rowList}>
                  {detail.relatedFindings.map((other) => (
                    <li key={other.findingId}>
                      <FindingLink finding={other} className={rowLink}>
                        <PackageVersion name={other.packageName} version={other.subject} />
                        <SourcePath path={other.manifestPath} className="flex-1" />
                        <StateBadge state={other.state} />
                      </FindingLink>
                    </li>
                  ))}
                </ul>
              </Section>
            )}
            <Timeline entries={findingTimeline(detail, advisory.data)} />
          </div>
          <aside aria-label="Advisory facts">
            {advisory.data && (
              <AdvisoryFacts advisory={advisory.data}>
                <Evaluated detail={detail} />
              </AdvisoryFacts>
            )}
          </aside>
        </div>
      </PreviewScope>
      <ReferencePreviewHost preview={preview} overlay="page" />
    </div>
  );
}

export function FindingPreview({ finding: key, onBack, onClose }: { finding: FindingKey } & PanelControls) {
  const scope = useSecurityScope();
  const query = useQuery(findingQuery(scope, key));
  const advisory = useQuery({ ...advisoryQuery(scope, query.data?.finding.advisory.advisoryId ?? ''), enabled: !!query.data });
  const triage = useTriage(key, query);
  if (!query.data)
    return (
      <PreviewPanel icon={<ShieldAlertIcon />} title="Finding" onBack={onBack} onClose={onClose}>
        {query.error instanceof BrowserError && query.error.status === 404 ? (
          <p className="p-4 text-muted-foreground">This finding is not available.</p>
        ) : (
          <QueryState query={query} loading="Loading finding…" className="px-4" />
        )}
      </PreviewPanel>
    );
  const detail = query.data,
    finding = detail.finding;
  return (
    <PreviewPanel
      icon={<ShieldAlertIcon className="text-evidence-foreground" />}
      title={finding.advisory.title ?? finding.advisory.advisoryId}
      provenance={<span className="font-mono">{finding.repositoryName}</span>}
      onBack={onBack}
      onClose={onClose}
      actions={
        <>
          <AskCorfedoAction reference={findingReference(finding)} description="Ask about this finding" />
          <OpenPage label="Open finding page">
            <Link to="/security/findings/$repositoryId/$findingId" params={{ ...key }}>
              <ArrowUpRightIcon />
            </Link>
          </OpenPage>
          {triage.allowed && (triage.canDismiss || triage.canReopen) && (
            <DropdownMenu>
              <DropdownMenuTrigger asChild>
                <Button variant="ghost" size="icon-sm" className="text-muted-foreground" aria-label="More finding actions">
                  <EllipsisIcon />
                </Button>
              </DropdownMenuTrigger>
              <DropdownMenuContent align="end">
                <TriageItems triage={triage} />
              </DropdownMenuContent>
            </DropdownMenu>
          )}
        </>
      }
    >
      <div className="grid gap-4 p-4">
        <FindingMeta detail={detail} />
        <TriageState triage={triage} detail={detail} />
        <FindingFacts detail={detail} />
        {advisory.data ? (
          <>
            <AdvisorySummary advisory={advisory.data} />
            <AdvisoryFacts advisory={advisory.data}>
              <Evaluated detail={detail} />
            </AdvisoryFacts>
          </>
        ) : (
          <QueryState query={advisory} loading="Loading advisory…" />
        )}
        <Timeline entries={findingTimeline(detail, advisory.data)} />
      </div>
    </PreviewPanel>
  );
}

/** Dated events of a finding, oldest first, on a vertical rule. */
function Timeline({ entries }: { entries: TimelineEntry[] }) {
  const icon = {
    published: <ShieldAlertIcon />,
    updated: <HistoryIcon />,
    detected: <CircleDotIcon />,
    dismissed: <CircleSlashIcon />,
    resolved: <CircleCheckIcon />,
  };
  const text = (entry: TimelineEntry) =>
    entry.kind === 'published' ? (
      <>
        Advisory published by the{' '}
        <a href={entry.source!.recordUrl} target="_blank" rel="noreferrer noopener" className="text-foreground hover:underline">
          {attributionName(entry.source!)}
        </a>
      </>
    ) : entry.kind === 'updated' ? (
      'Advisory updated'
    ) : entry.kind === 'detected' ? (
      <>
        Detected in <span className="font-mono text-code text-foreground">{entry.manifest}</span>
      </>
    ) : entry.kind === 'dismissed' ? (
      `Dismissed as ${entry.reason} by ${entry.actor}`
    ) : (
      resolutionText(entry.resolution)
    );
  return (
    <ol className="grid gap-3">
      {entries.map((entry, index) => (
        <li key={index} className="relative flex items-center gap-3 text-sm">
          {index < entries.length - 1 && <span className="absolute top-7 bottom-[-0.75rem] left-3.5 w-px bg-border" aria-hidden="true" />}
          <span
            className="grid size-7 shrink-0 place-items-center rounded-full border bg-card text-muted-foreground [&_svg]:size-3.5"
            aria-hidden="true"
          >
            {icon[entry.kind]}
          </span>
          <span className="text-muted-foreground">
            {text(entry)} <span className="tabular">on {day(entry.at)}</span>
          </span>
        </li>
      ))}
    </ol>
  );
}

/** When an unresolved finding was last checked against its repository's evidence and the advisories. */
function Evaluated({ detail }: { detail: BrowserSecurityFindingDetail }) {
  if (detail.finding.state === 'Resolved' || !detail.evaluatedAt) return null;
  return (
    <Facts title="Last evaluated">
      <p className="tabular">{formatDateTime(detail.evaluatedAt)}</p>
    </Facts>
  );
}
