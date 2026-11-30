import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import type { BrowserRepository } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Callout, Failure } from '../../../components/Primitives';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';
import { tenantQuery } from '../../access/queries';
import { buildsQuery, overviewBuilds, repositoryConnectionsQuery } from '../data/queries';
import { phaseLabels, shortCommit } from '../model';
import { failureLabels } from './builds';
import { IndexNow, useIndexRequest } from './header';
import { nextStep } from './nextStep';
import { TabLink } from './tabs';

/** What search uses while the repository is not indexed at its latest commit. */
const searchUses = (repository: BrowserRepository) =>
  repository.publishedCommit ? (
    <>
      Search still uses commit <span className="font-mono text-code">{shortCommit(repository.publishedCommit)}</span>.
    </>
  ) : (
    'The repository is not searchable yet.'
  );

/**
 * The one condition that keeps the repository from being indexed at its latest commit, with the action that resolves it when the caller may
 * take it. Nothing is shown when the repository is indexed and a source can provide it.
 */
export function NextStepCallout({ repository, className }: { repository: BrowserRepository; className?: string }) {
  const scope = useSecurityScope();
  const connections = useQuery(repositoryConnectionsQuery(scope, repository.repositoryId));
  const builds = useQuery(buildsQuery(scope, repository.repositoryId, undefined, overviewBuilds));
  const sourcesReadable = useQuery(tenantQuery(scope)).data?.permissions.includes('SourcesRead') ?? false;
  const index = useIndexRequest(repository.repositoryId);
  const usable = connections.data && connections.data.connections.some((connection) => connection.usedForBuilds);
  const step = nextStep(repository, usable, builds.data?.builds[0]);
  if (!step) return null;
  const writable = repository.permissions.includes('IndexingWrite');
  const indexNow = writable && <IndexNow repository={repository} request={index} size="sm" />;
  const callout = (() => {
    switch (step.kind) {
      case 'paused':
        return (
          <Callout
            tone="warning"
            title="Indexing is turned off."
            action={
              writable && (
                <Button asChild variant="outline" size="sm">
                  <TabLink repository={repository} tab="settings">
                    Indexing settings
                  </TabLink>
                </Button>
              )
            }
          >
            New commits are not indexed. {searchUses(repository)}
          </Callout>
        );
      case 'noSource':
        return (
          <Callout
            tone="warning"
            title="No source can provide this repository."
            action={
              sourcesReadable && (
                <Button asChild variant="outline" size="sm">
                  <Link to="/settings/sources">Sources</Link>
                </Button>
              )
            }
          >
            It cannot be indexed until a source with access to it links it. {searchUses(repository)}
          </Callout>
        );
      case 'preparing':
        return (
          <Callout tone="info" title={`Indexing: ${phaseLabels[repository.build?.phase ?? 'Queued'].toLowerCase()}.`}>
            {repository.publishedCommit ? (
              <>
                Search uses commit <span className="font-mono text-code">{shortCommit(repository.publishedCommit)}</span> until the new
                index is ready.
              </>
            ) : (
              'The repository becomes searchable when the first index is ready.'
            )}
          </Callout>
        );
      case 'failed':
        return (
          <Callout
            tone="danger"
            action={indexNow}
            title={step.atLatestCommit ? 'Indexing failed at the latest commit.' : 'The latest indexing failed.'}
          >
            {step.failure && `${failureLabels[step.failure]}. `}
            {searchUses(repository)}
            {step.atLatestCommit && ' Reindex, or wait for a new commit.'}
          </Callout>
        );
      case 'unavailable':
        return (
          <Callout tone="warning" title="Search cannot reach the index right now.">
            The repository is indexed, but it is left out of search until its index is served again.
          </Callout>
        );
      case 'notIndexed':
        return (
          <Callout tone="info" action={indexNow} title="Not indexed yet.">
            The repository becomes searchable when the first index is ready.
          </Callout>
        );
    }
  })();
  return (
    <div className={cn('grid gap-3', className)}>
      {callout}
      {index.isError && <Failure className="my-0" error={index.error} title="Indexing was not requested" />}
    </div>
  );
}
