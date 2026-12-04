import { useQuery } from '@tanstack/react-query';
import { Link, Navigate, Outlet, useMatch, useMatches, useParams, type LinkProps } from '@tanstack/react-router';
import type { BrowserRepositoryName } from '../../../api/generated';
import { BrowserError } from '../../../api/http';
import { ChevronLeftIcon, SettingsIcon } from 'lucide-react';
import { useSecurityScope } from '../../../app/context';
import { Loading, PageTitle } from '../../../components/Primitives';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';
import { QueryState } from '../../security/parts';
import { tenantQuery } from '../../access/queries';
import { repositoryIdParam, repositoryParamOf } from '../address';
import { repositoryLookupQuery } from '../data/queries';
import { RepositoryContext } from './context';
import { RepositoryHeader, useRepositoryRead } from './header';
import { ActionSkeleton, FactsLineSkeleton, OverviewSkeleton, TabsSkeleton } from './skeleton';
import { RepositoryTabs } from './tabs';
import { NotFound } from '../../../components/corfedo/NotFound';

/**
 * The shared repository page: the repository header and route tabs. Only built tabs
 * are shown; Code is disabled until a build is published. Processing, Access and Settings follow the caller's repository permissions; for
 * workspace administrators who read sources they live on the details page under Settings instead, which "Manage repository" opens and to
 * which their links redirect.
 *
 * The address names the repository (features/repositories/address.ts): a name is looked up first, a name several repositories share shows
 * them to choose from, a name that matches none is not found, and an ID permalink is replaced with the readable address of the same tab
 * when that address names the same repository.
 */
export function RepositoryLayout() {
  const scope = useSecurityScope();
  const { repository: param } = useParams({ from: '/workspace/repositories/$repository' });
  const permalink = repositoryIdParam(param);
  const lookup = useQuery({ ...repositoryLookupQuery(scope, param), enabled: !permalink });
  const repositoryId = permalink ?? lookup.data?.repository?.repositoryId;
  const result = useRepositoryRead(repositoryId);
  // Canonical names can repeat, so the readable address is looked up before it replaces a permalink.
  const readable = result.data && repositoryParamOf(result.data);
  const back = useQuery({ ...repositoryLookupQuery(scope, readable ?? ''), enabled: !!permalink && !!readable && readable !== param });
  const tenant = useQuery(tenantQuery(scope));
  const settings = tenant.data?.permissions.includes('SourcesRead') ?? false;
  const address = useAddress();
  const trail = (
    <Link to="/repositories" className="inline-flex items-center gap-0.5 hover:text-foreground">
      <ChevronLeftIcon className="size-4" aria-hidden="true" />
      Repositories
    </Link>
  );
  const repository = result.data;
  // The page shares the centred 1280 px width of the other workspace pages; the code browser takes the full width for long lines and its
  // side panels.
  const code = !!useMatch({ from: '/workspace/repositories/$repository/code/$', shouldThrow: false });
  const overview = !!useMatch({ from: '/workspace/repositories/$repository/', shouldThrow: false });
  const processing = useMatch({ from: '/workspace/repositories/$repository/processing', shouldThrow: false });
  const access = !!useMatch({ from: '/workspace/repositories/$repository/access', shouldThrow: false });
  const settingsTab = !!useMatch({ from: '/workspace/repositories/$repository/settings', shouldThrow: false });
  const frame = cn('w-full px-6 py-6 max-sm:px-4', !code && 'mx-auto max-w-7xl');
  if (missing(lookup.error) || missing(result.error))
    return (
      <NotFound title="Repository not found" action={<Link to="/repositories">All repositories</Link>}>
        It doesn’t exist in this workspace, or you don’t have access to it.
      </NotFound>
    );
  if (lookup.data && !lookup.data.repository) {
    const candidates = lookup.data.candidates;
    // A canonical name that repeats opens its repository by ID.
    const target = (candidate: BrowserRepositoryName) =>
      candidates.filter((other) => other.name.toLowerCase() === candidate.name.toLowerCase()).length > 1
        ? candidate.repositoryId
        : candidate.name;
    return (
      <div className={frame}>
        <PageTitle title="Choose a repository" trail={trail}>
          Several repositories are named {param}.
        </PageTitle>
        <ul className="space-y-2">
          {candidates.map((candidate) => (
            <li key={candidate.repositoryId}>
              <Link {...address(target(candidate))} className="font-mono link">
                {candidate.name}
              </Link>
            </li>
          ))}
        </ul>
      </div>
    );
  }
  // A management tab waits for the workspace permissions that decide whether it redirects.
  if (!repository || ((processing || access || settingsTab) && tenant.isPending)) {
    const query = permalink || lookup.isSuccess ? result : lookup;
    return (
      <div className={frame}>
        <PageTitle title="Repository" trail={trail} actions={!query.isError && <ActionSkeleton />}>
          {!query.isError && <FactsLineSkeleton />}
        </PageTitle>
        {query.isError ? (
          <QueryState query={query} loading="Loading repository…" />
        ) : (
          <Loading
            skeleton={
              <>
                <TabsSkeleton />
                {overview && <OverviewSkeleton />}
              </>
            }
          >
            Loading repository…
          </Loading>
        )}
      </div>
    );
  }
  const params = { repositoryId: repository.repositoryId };
  if (settings && processing)
    return <Navigate to="/settings/repositories/$repositoryId/processing" params={params} search={processing.search} replace />;
  if (settings && access) return <Navigate to="/settings/repositories/$repositoryId/access" params={params} replace />;
  if (settings && settingsTab) return <Navigate to="/settings/repositories/$repositoryId/settings" params={params} replace />;
  if (permalink && readable && readable !== param && back.data?.repository?.repositoryId === repository.repositoryId)
    return <Navigate {...address(readable)} replace />;
  return (
    <div className={frame}>
      <RepositoryHeader
        repository={repository}
        trail={trail}
        actions={
          settings && (
            <Button asChild variant="outline">
              <Link to="/settings/repositories/$repositoryId" params={params}>
                <SettingsIcon aria-hidden="true" />
                Manage repository
              </Link>
            </Button>
          )
        }
      />
      <RepositoryTabs repository={repository} frame="shared" management={!settings} />
      <RepositoryContext.Provider value={{ repository, frame: 'shared' }}>
        <Outlet />
      </RepositoryContext.Provider>
    </div>
  );
}

const missing = (error: unknown) => error instanceof BrowserError && error.status === 404;

// The open tab, its params and search with another `repository` param.
function useAddress() {
  const match = useMatches({ select: (matches) => matches[matches.length - 1] });
  return (repository: string) =>
    ({ to: match.fullPath, params: { ...match.params, repository }, search: match.search }) as unknown as LinkProps;
}
