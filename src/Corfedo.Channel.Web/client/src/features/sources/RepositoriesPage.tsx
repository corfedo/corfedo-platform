import { useNavigate, useSearch } from '@tanstack/react-router';
import { useHandoff } from '../../app/handoff';
import { PageTitle } from '../../components/Primitives';
import { RowLink } from '../../components/corfedo/DataTable';
import { RepositoryTable } from '../repositories/RepositoryTable';
import type { DirectorySearch } from '../repositories/search';
import { lastCheckColumn } from './parts';

/**
 * `/settings/repositories`: every repository of the workspace's sources with its status and latest change check, filtered by name, status,
 * build state, source and the forge's flags. Rows open the repository's details page under Settings; deleting a repository there returns here.
 */
export function RepositoriesPage() {
  const search = useSearch({ from: '/workspace/settings/repositories' }) as DirectorySearch;
  const navigate = useNavigate({ from: '/settings/repositories' });
  const deleted = useHandoff('repositoryDeleted');
  return (
    <>
      <PageTitle title="Repositories">Indexing status and the latest change check of each repository your sources provide.</PageTitle>
      {deleted && (
        <p role="status" className="mb-4 text-muted-foreground">
          {deleted}
        </p>
      )}
      <RepositoryTable
        search={search}
        columns={[lastCheckColumn]}
        builds
        onSearch={(next, replace = false) => navigate({ search: (previous) => ({ ...previous, ...next }), replace })}
        link={(row, name) => (
          <RowLink to="/settings/repositories/$repositoryId" params={{ repositoryId: row.repositoryId }} className="min-w-0 truncate">
            {name}
          </RowLink>
        )}
      />
    </>
  );
}
