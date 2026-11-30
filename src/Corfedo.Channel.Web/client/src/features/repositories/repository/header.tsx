import type { ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { ExternalLinkIcon, GitBranchIcon, Loader2Icon, RefreshCwIcon } from 'lucide-react';
import { browserIndexConfiguration, browserRequestIndexBuild, type BrowserRepository } from '../../../api/generated';
import { responseData } from '../../../api/http';
import { useSecurityScope } from '../../../app/context';
import { useWriteAction } from '../../../app/writeAction';
import { Callout, Failure, PageTitle } from '../../../components/Primitives';
import { WriteButton } from '../../../components/corfedo/WriteButton';
import { ago, formatDate, formatDateTime } from '../../../lib/time';
import { Button } from '@/components/ui/button';
import { repositoryKeys, repositoryQuery } from '../data/queries';
import { canonicalName, forgeHostOf, inProgress, isCommitRef, providerName, refName } from '../model';
import { ForgeIcon, StatusBadge } from '../parts';

// The repository read refreshes at this interval while the repository's current build is preparing.
const refreshInterval = 30_000;

/** The repository read of a repository layout, refreshed while a build is preparing. */
export function useRepositoryRead(repositoryId: string | undefined) {
  const scope = useSecurityScope();
  return useQuery({
    ...repositoryQuery(scope, repositoryId ?? ''),
    enabled: !!repositoryId,
    refetchInterval: (query) => (query.state.data && inProgress(query.state.data) ? refreshInterval : false),
  });
}

/**
 * The repository header: name, status, forge host, indexed ref and published build,
 * with Index now for callers with the repository's IndexingWrite, the forge link and the layout's own `actions`.
 */
export function RepositoryHeader({
  repository,
  trail,
  page,
  actions,
}: {
  repository: BrowserRepository;
  trail: ReactNode;
  page?: string;
  actions?: ReactNode;
}) {
  const forge = providerName(repository.provider);
  const index = useIndexRequest(repository.repositoryId);
  return (
    <>
      <PageTitle
        title={repository.name}
        page={page ?? canonicalName(repository.forgeOrigin, repository.name)}
        trail={trail}
        actions={
          <>
            {repository.permissions.includes('IndexingWrite') && <IndexNow repository={repository} request={index} />}
            {repository.webUrl && forge && (
              <Button asChild variant="outline">
                <a href={repository.webUrl} target="_blank" rel="noopener noreferrer">
                  <ForgeIcon provider={repository.provider} className="size-4" />
                  Open on {forge}
                  <ExternalLinkIcon className="text-muted-foreground" aria-hidden="true" />
                </a>
              </Button>
            )}
            {actions}
          </>
        }
      >
        <span className="flex flex-wrap items-center gap-x-4 gap-y-1.5">
          <StatusBadge status={repository.status} build={repository.build} indexingEnabled={repository.indexingEnabled} note />
          <span className="text-sm">{forgeHostOf(repository.forgeOrigin)}</span>
          {repository.publishedRef && !isCommitRef(repository.publishedRef) && (
            <span className="inline-flex items-center gap-1.5" title="Indexed ref">
              <GitBranchIcon className="size-4 shrink-0" aria-hidden="true" />
              <span className="sr-only">Indexed ref </span>
              <span className="font-mono text-code text-foreground">{refName(repository.publishedRef)}</span>
            </span>
          )}
          {repository.publishedCommit && repository.publishedAt && (
            <time dateTime={repository.publishedAt} title={formatDateTime(repository.publishedAt)} className="tabular">
              Indexed {ago(repository.publishedAt)}
            </time>
          )}
        </span>
      </PageTitle>
      {repository.goneSince && (
        <Callout tone="warning" className="-mt-2 mb-6" title={`Not found on ${forge ?? 'its forge'}.`}>
          No connected source has found this repository since {formatDate(repository.goneSince)}. Search and repository lists leave it out.
          Its indexed code stays here until an administrator deletes the repository.
        </Callout>
      )}
      {index.isError && <Failure className="-mt-2 mb-6" error={index.error} title="Indexing was not requested" />}
    </>
  );
}

/**
 * Requests an index of the repository's configured ref with a new idempotency key, even when nothing changed. A build still preparing at the
 * same commit and configuration answers the request instead of being restarted.
 */
export function useIndexRequest(repositoryId: string) {
  const scope = useSecurityScope();
  return useMutation({
    mutationFn: () =>
      scope.run(async (signal) => {
        const configuration = await responseData(browserIndexConfiguration({ client: scope.client, signal, path: { repositoryId } }));
        return responseData(
          browserRequestIndexBuild({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { repositoryId },
            body: { expectedConfigurationRevision: configuration.revision, idempotencyKey: crypto.randomUUID() },
          }),
        );
      }),
    onSettled: () => {
      if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: repositoryKeys.all(scope) });
    },
  });
}

/**
 * Index now before the repository's first index, Reindex now afterwards. Offered with the repository's IndexingWrite; unavailable while
 * indexing is turned off for the repository and while a build is preparing.
 */
export function IndexNow({
  repository,
  request,
  size,
}: {
  repository: BrowserRepository;
  request: ReturnType<typeof useIndexRequest>;
  size?: 'sm';
}) {
  const write = useWriteAction('IndexingWrite', repository.permissions);
  const preparing = inProgress(repository);
  return (
    <WriteButton
      action={write}
      variant="outline"
      size={size}
      disabled={request.isPending || preparing || !repository.indexingEnabled}
      title={
        !repository.indexingEnabled ? 'Indexing is turned off for this repository' : preparing ? 'A new index is being prepared' : undefined
      }
      onClick={() => request.mutate()}
    >
      {request.isPending ? <Loader2Icon className="animate-spin" aria-hidden="true" /> : <RefreshCwIcon aria-hidden="true" />}
      {preparing ? 'Indexing…' : repository.status === 'NotIndexed' ? 'Index now' : 'Reindex now'}
    </WriteButton>
  );
}
