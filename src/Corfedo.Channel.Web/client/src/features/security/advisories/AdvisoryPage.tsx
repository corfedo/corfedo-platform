import { useQuery } from '@tanstack/react-query';
import { Link, useParams } from '@tanstack/react-router';
import { ArrowUpRightIcon, ChevronRightIcon, ExternalLinkIcon, PackageIcon, ShieldAlertIcon } from 'lucide-react';
import type { BrowserAdvisory } from '../../../api/generated';
import { BrowserError } from '../../../api/http';
import { useSecurityScope } from '../../../app/context';
import { PageTitle, Section } from '../../../components/Primitives';
import { DataTable } from '../../../components/corfedo/DataTable';
import type { PanelControls } from '../../../components/corfedo/PreviewHost';
import { PreviewPanel } from '../../../components/corfedo/PreviewPanel';
import { SourcePath } from '../../../components/corfedo/Evidence';
import { Markdown } from '../../../components/corfedo/Markdown';
import { AskCorfedo, AskCorfedoAction } from '../../../components/corfedo/AskCorfedo';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';
import { advisoryQuery } from '../data/queries';
import {
  advisoryReference,
  affectedText,
  day,
  describingMember,
  ecosystemNames,
  memberText,
  packageToken,
  type PackageKey,
} from '../model';
import {
  ClassificationBadge,
  QueryState,
  SeverityBadge,
  StateBadge,
  mono,
  FindingLink,
  OpenPage,
  PackageVersion,
  page,
  rowList,
} from '../parts';
import { AdvisoryFacts, References } from './AdvisoryFacts';
import { NotFound } from '../../../components/corfedo/NotFound';

/** The advisory's first publication and latest modification over its members. */
function advisoryDates(advisory: BrowserAdvisory) {
  const published = advisory.members
    .map((member) => member.published)
    .filter((value): value is string => !!value)
    .sort()[0];
  const modified = advisory.members
    .map((member) => member.modified)
    .sort()
    .at(-1);
  const withdrawn = advisory.members
    .map((member) => member.withdrawn)
    .filter((value): value is string => !!value)
    .sort()
    .at(-1);
  return { published, modified, withdrawn };
}

/** Severity and classification badges with the advisory dates: the line under an advisory's title. */
function AdvisoryMeta({ advisory }: { advisory: BrowserAdvisory }) {
  const { published, modified, withdrawn } = advisoryDates(advisory);
  return (
    <span className="flex flex-wrap items-center gap-2">
      <SeverityBadge severity={advisory.advisory.severity} />
      <ClassificationBadge classification={advisory.advisory.classification} />
      <span className="text-muted-foreground tabular">
        {published && `· published ${day(published)}`}
        {modified && day(modified) !== day(published) && ` · updated ${day(modified)}`}
        {advisory.advisory.classification === 'Withdrawn' && withdrawn && ` · withdrawn ${day(withdrawn)}`}
      </span>
    </span>
  );
}

/** Affected and patched versions per affected entry, as the advisory publishes them. */
function AffectedVersions({ advisory }: { advisory: BrowserAdvisory }) {
  if (advisory.affectedPackages.length === 0) return null;
  return (
    <DataTable
      caption="Affected versions"
      rows={advisory.affectedPackages}
      rowKey={(entry) => `${entry.source.osvId}:${entry.affectedOrdinal}`}
      empty={null}
      columns={[
        {
          header: 'Package',
          primary: true,
          cell: (entry) => (
            <>
              <span className={mono}>{entry.name ?? '—'}</span>{' '}
              <span className="text-muted-foreground">
                ({entry.ecosystem ? ecosystemNames[entry.ecosystem] : (entry.osvEcosystem ?? 'unknown')})
              </span>
            </>
          ),
        },
        { header: 'Affected versions', type: 'mono', wrap: true, cell: (entry) => affectedText(entry.ranges, entry.versions) || '—' },
        {
          header: 'Patched versions',
          type: 'mono',
          wrap: true,
          muted: false,
          cell: (entry) =>
            entry.fixedVersions.length ? entry.fixedVersions.join(', ') : <span className="text-muted-foreground">None</span>,
        },
      ]}
    />
  );
}

/** The advisory text with its references, one per line. */
function AdvisoryDescription({ advisory }: { advisory: BrowserAdvisory }) {
  const member = describingMember(advisory);
  const text = memberText(member);
  return (
    <div className="grid gap-4">
      {text ? (
        <div className="max-w-[75ch]">
          <Markdown text={text} size="sm" />
        </div>
      ) : (
        <p className="text-muted-foreground">The advisory publishes no description.</p>
      )}
      {member && member.references.length > 0 && <References urls={member.references.map((reference) => reference.url)} />}
    </div>
  );
}

function AffectedInWorkspace({ advisory }: { advisory: BrowserAdvisory }) {
  if (advisory.affectedInWorkspace.length === 0)
    return <p className="text-muted-foreground">No scanned repository contains an affected version.</p>;
  return (
    <>
      <ul className={rowList}>
        {advisory.affectedInWorkspace.map((repository) => (
          <li key={repository.repositoryId} className="px-3 py-2">
            <p className="mb-1 font-mono text-code font-medium">{repository.name}</p>
            <ul className="grid gap-1">
              {repository.findings.map((row) => (
                <li key={row.findingId}>
                  <FindingLink finding={row} className="flex flex-wrap items-center gap-3 rounded-md px-1 hover:bg-accent">
                    <PackageVersion name={row.packageName} version={row.subject} />
                    <SourcePath path={row.manifestPath} className="flex-1 text-muted-foreground" />
                    <StateBadge state={row.state} />
                  </FindingLink>
                </li>
              ))}
            </ul>
          </li>
        ))}
      </ul>
      {advisory.affectedTruncated && <p className="mt-2 text-xs text-muted-foreground">Showing the first 1,000 findings.</p>}
    </>
  );
}

/** The first affected entry the platform maps to an ecosystem, for the package page link. */
function advisoryPackage(advisory: BrowserAdvisory): PackageKey | undefined {
  const entry = advisory.affectedPackages.find((item) => item.ecosystem && item.name);
  return entry && { ecosystem: entry.ecosystem!, name: entry.name! };
}

/** Loads an advisory; a missing advisory is the not-found page. */
function useAdvisory(id: string) {
  const scope = useSecurityScope();
  return useQuery(advisoryQuery(scope, id));
}

export function AdvisoryPreview({ id, onBack, onClose }: { id: string } & PanelControls) {
  const query = useAdvisory(id);
  if (!query.data)
    return (
      <PreviewPanel icon={<ShieldAlertIcon />} title="Advisory" onBack={onBack} onClose={onClose}>
        {query.error instanceof BrowserError && query.error.status === 404 ? (
          <p className="p-4 text-muted-foreground">This advisory is not available.</p>
        ) : (
          <QueryState query={query} loading="Loading advisory…" className="px-4" />
        )}
      </PreviewPanel>
    );
  const advisory = query.data,
    heading = advisory.advisory;
  return (
    <PreviewPanel
      icon={<ShieldAlertIcon />}
      title={heading.title ?? heading.advisoryId}
      provenance={<span className="font-mono">{heading.advisoryId}</span>}
      onBack={onBack}
      onClose={onClose}
      actions={
        <>
          <AskCorfedoAction reference={advisoryReference(heading.advisoryId, heading.title)} description="Ask about this advisory" />
          <OpenPage label="Open advisory page">
            <Link to="/security/advisories/$advisoryId" params={{ advisoryId: heading.advisoryId }}>
              <ArrowUpRightIcon />
            </Link>
          </OpenPage>
        </>
      }
    >
      <div className="grid gap-6 p-4">
        <AdvisoryMeta advisory={advisory} />
        <AffectedVersions advisory={advisory} />
        <AdvisoryDescription advisory={advisory} />
        <section>
          <h3 className="mb-2 font-medium">Affected in this workspace</h3>
          <AffectedInWorkspace advisory={advisory} />
        </section>
        <AdvisoryFacts advisory={advisory} />
      </div>
    </PreviewPanel>
  );
}

export function AdvisoryPage() {
  const { advisoryId } = useParams({ from: '/workspace/security/advisories/$advisoryId' });
  const query = useAdvisory(advisoryId);
  if (query.error instanceof BrowserError && query.error.status === 404)
    return (
      <NotFound
        title="Advisory not found"
        action={
          <Link to="/security/advisories" search={{}}>
            All advisories
          </Link>
        }
      >
        There’s no advisory with this ID.
      </NotFound>
    );
  const trail = (
    <Link to="/security/advisories" search={{}} className="hover:underline">
      Advisories
    </Link>
  );
  if (!query.data)
    return (
      <div className={cn(page, 'max-w-5xl')}>
        <PageTitle title={advisoryId} trail={trail} />
        <QueryState query={query} loading="Loading advisory…" />
      </div>
    );
  const advisory = query.data,
    heading = advisory.advisory;
  const pkg = advisoryPackage(advisory);
  const original = (heading.titleSource ?? advisory.members[0]?.source)?.recordUrl;
  return (
    <div className={cn(page, 'max-w-5xl')}>
      <PageTitle
        title={heading.title ?? heading.advisoryId}
        page={heading.advisoryId}
        trail={
          <>
            {trail}
            <ChevronRightIcon className="mx-1 inline size-3.5 align-[-0.15em]" aria-hidden="true" />
            <span className="font-mono text-code">{heading.advisoryId}</span>
          </>
        }
        actions={
          <>
            <AskCorfedo
              reference={advisoryReference(heading.advisoryId, heading.title)}
              description="Ask about this advisory in a new conversation"
            />
            {original && (
              <Button asChild variant="outline">
                <a href={original} target="_blank" rel="noreferrer noopener">
                  <ExternalLinkIcon />
                  View original advisory
                </a>
              </Button>
            )}
          </>
        }
      >
        <AdvisoryMeta advisory={advisory} />
      </PageTitle>
      <div className="grid gap-8 lg:grid-cols-[minmax(0,1fr)_18rem]">
        <div className="min-w-0">
          <div className="mb-8">
            <AffectedVersions advisory={advisory} />
          </div>
          <Section title="Description">
            <AdvisoryDescription advisory={advisory} />
          </Section>
          <Section title="Affected in this workspace">
            <AffectedInWorkspace advisory={advisory} />
          </Section>
          {pkg && (
            <Link
              to="/security/packages/$packageId"
              params={{ packageId: packageToken(pkg) }}
              className="inline-flex items-center gap-1 text-sm font-medium link"
            >
              <PackageIcon className="size-4" aria-hidden="true" />
              Versions of {pkg.name} in use
            </Link>
          )}
        </div>
        <aside aria-label="Advisory facts">
          <AdvisoryFacts advisory={advisory} />
        </aside>
      </div>
    </div>
  );
}
