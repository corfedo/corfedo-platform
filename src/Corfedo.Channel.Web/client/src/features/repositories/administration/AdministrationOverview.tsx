import type { ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import type { BrowserRepository } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Failure, Loading, Section } from '../../../components/Primitives';
import { DataTable } from '../../../components/corfedo/DataTable';
import { ago, formatDateTime } from '../../../lib/time';
import { Button } from '@/components/ui/button';
import { QueryState } from '../../security/parts';
import { LastCheck } from '../../sources/parts';
import { buildsQuery, overviewBuilds, indexConfigurationQuery, repositoryAccessQuery } from '../data/queries';
import { isCommitRef, refName, refSelectorLabel, shortCommit } from '../model';
import { useRepository } from '../repository/context';
import { NextStepCallout } from '../repository/NextStepCallout';
import { buildColumns } from '../repository/ProcessingPage';
import { SecurityCoverage } from '../repository/SecurityCoverage';
import { SourceList } from '../repository/SettingsPage';
import { TabLink } from '../repository/tabs';

/**
 * The details page's Overview: what keeps the repository from being indexed, what search uses and
 * how indexing is set up, the latest builds, the sources that provide it, who has access and its security coverage. The README and search
 * stay on the shared repository page.
 */
export function AdministrationOverview() {
  const repository = useRepository();
  return (
    <>
      <NextStepCallout repository={repository} className="mb-6" />
      <Section title="Indexing">
        <dl className="surface-group divide-y divide-hairline">
          <Row label="Search uses">
            <SearchUses repository={repository} />
          </Row>
          <Row label="Indexing">{repository.indexingEnabled ? 'On' : 'Turned off'}</Row>
          <Row label="Configured ref">
            <ConfiguredRef repository={repository} />
          </Row>
          {repository.permissions.includes('IndexingRead') && (
            <Row label="Last check">
              <LastCheck check={repository} buildFailure={false} />
            </Row>
          )}
        </dl>
      </Section>
      {repository.permissions.includes('IndexingRead') && <LatestBuilds repository={repository} />}
      <div className="grid gap-x-8 md:grid-cols-3">
        {repository.permissions.includes('IndexingRead') && (
          <Section title="Sources">
            <SourceList repository={repository} />
          </Section>
        )}
        {repository.permissions.includes('AdministrationRead') && <AccessSummary repository={repository} />}
        <SecurityCoverage repository={repository}>{(content) => <Section title="Security">{content}</Section>}</SecurityCoverage>
      </div>
    </>
  );
}

function Row({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="grid gap-x-4 gap-y-1 px-4 py-2.5 sm:grid-cols-[10rem_minmax(0,1fr)]">
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="min-w-0">{children}</dd>
    </div>
  );
}

/** The published build search reads: its commit, the ref it was requested for and when it was published. */
function SearchUses({ repository }: { repository: BrowserRepository }) {
  if (!repository.publishedCommit) return <span className="text-muted-foreground">Not indexed yet</span>;
  return (
    <span>
      Commit <span className="font-mono text-code">{shortCommit(repository.publishedCommit)}</span>
      {repository.publishedRef && !isCommitRef(repository.publishedRef) && (
        <>
          {' '}
          from <span className="font-mono text-code">{refName(repository.publishedRef)}</span>
        </>
      )}
      {repository.publishedAt && (
        <time dateTime={repository.publishedAt} title={formatDateTime(repository.publishedAt)} className="text-muted-foreground tabular">
          {' '}
          · indexed {ago(repository.publishedAt)}
        </time>
      )}
    </span>
  );
}

/** The ref the next build indexes, which differs from the published build's ref after a change. */
function ConfiguredRef({ repository }: { repository: BrowserRepository }) {
  const scope = useSecurityScope();
  const configuration = useQuery(indexConfigurationQuery(scope, repository.repositoryId));
  if (configuration.isPending) return <Loading>Loading…</Loading>;
  if (configuration.isError) return <Failure className="my-0" error={configuration.error} retry={() => void configuration.refetch()} />;
  return <span className="font-mono text-code">{refSelectorLabel(configuration.data.refSelector)}</span>;
}

function LatestBuilds({ repository }: { repository: BrowserRepository }) {
  const scope = useSecurityScope();
  const builds = useQuery(buildsQuery(scope, repository.repositoryId, undefined, overviewBuilds));
  return (
    <Section
      title="Recent indexing"
      actions={
        builds.data?.nextCursor && (
          <Button asChild variant="outline" size="sm">
            <TabLink repository={repository} tab="processing">
              Full history
            </TabLink>
          </Button>
        )
      }
    >
      {!builds.data ? (
        <QueryState query={builds} loading="Loading indexing history…" />
      ) : (
        <DataTable
          caption={`Recent indexing of ${repository.name}`}
          rows={builds.data.builds}
          rowKey={(build) => build.buildId}
          align="top"
          empty="Nothing has been indexed yet."
          columns={buildColumns}
        />
      )}
    </Section>
  );
}

const count = (value: number, one: string, many: string) => `${value.toLocaleString('en-US')} ${value === 1 ? one : many}`;

/** Who has access: direct access, workspace permissions that reach every repository, the workspace administrators and the default repository role. */
function AccessSummary({ repository }: { repository: BrowserRepository }) {
  const scope = useSecurityScope();
  const access = useQuery(repositoryAccessQuery(scope, repository.repositoryId));
  return (
    <Section title="Access">
      {!access.data ? (
        <QueryState query={access} loading="Loading access…" />
      ) : (
        <ul className="grid gap-0.5">
          <li>{count(Number(access.data.bindingCount), 'member or group with direct access', 'members or groups with direct access')}</li>
          <li>
            {count(
              Number(access.data.tenantRoleBindingCount),
              'workspace permission on every repository',
              'workspace permissions on every repository',
            )}
          </li>
          <li>{count(Number(access.data.administratorCount), 'workspace administrator', 'workspace administrators')}</li>
          <li>{access.data.baseRole === 'Reader' ? 'Every person is a Reader' : 'No default repository role'}</li>
          <li className="mt-1.5">
            <TabLink repository={repository} tab="access" className="link">
              {repository.permissions.includes('AdministrationWrite') ? 'Manage access' : 'View access'}
            </TabLink>
          </li>
        </ul>
      )}
    </Section>
  );
}
