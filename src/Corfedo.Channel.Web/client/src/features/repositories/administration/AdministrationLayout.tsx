import { Link, Outlet } from '@tanstack/react-router';
import { ArrowUpRightIcon } from 'lucide-react';
import { PageTitle } from '../../../components/Primitives';
import { Button } from '@/components/ui/button';
import { QueryState } from '../../security/parts';
import { repositoryParamOf } from '../address';
import { canonicalName } from '../model';
import { RepositoryContext } from '../repository/context';
import { RepositoryHeader, useRepositoryRead } from '../repository/header';
import { RepositoryTabs } from '../repository/tabs';

/**
 * `/settings/repositories/:repositoryId`: the workspace administrators' repository details inside
 * the Settings frame. The repository header with "Open repository page" for its README and code, then Overview, Processing, Access and
 * Settings by the caller's repository permissions; the tabs are the shared page's components.
 */
export function AdministrationLayout({ repositoryId }: { repositoryId: string }) {
  const result = useRepositoryRead(repositoryId);
  const trail = (
    <Link to="/settings/repositories" className="hover:underline">
      Repositories
    </Link>
  );
  const repository = result.data;
  if (!repository)
    return (
      <>
        <PageTitle title="Repository" trail={trail} />
        <QueryState query={result} loading="Loading repository…" />
      </>
    );
  return (
    <>
      <RepositoryHeader
        repository={repository}
        trail={trail}
        page={`${canonicalName(repository.forgeOrigin, repository.name)} · Repositories`}
        actions={
          <Button asChild variant="outline">
            <Link to="/repositories/$repository" params={{ repository: repositoryParamOf(repository) }}>
              Open repository page
              <ArrowUpRightIcon className="text-muted-foreground" aria-hidden="true" />
            </Link>
          </Button>
        }
      />
      <RepositoryTabs repository={repository} frame="settings" management />
      <RepositoryContext.Provider value={{ repository, frame: 'settings' }}>
        <Outlet />
      </RepositoryContext.Provider>
    </>
  );
}
