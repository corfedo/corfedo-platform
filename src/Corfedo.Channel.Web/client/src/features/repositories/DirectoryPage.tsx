import { useQuery } from '@tanstack/react-query';
import { Link, useNavigate, useParams, useSearch } from '@tanstack/react-router';
import { PlugIcon } from 'lucide-react';
import { useSecurityScope } from '../../app/context';
import { useHandoff } from '../../app/handoff';
import { PageTitle } from '../../components/Primitives';
import { RowLink } from '../../components/corfedo/DataTable';
import { Button } from '@/components/ui/button';
import { tenantQuery } from '../access/queries';
import { summaryQuery } from './data/queries';
import { RepositoryTable } from './RepositoryTable';
import type { DirectorySearch } from './search';
import { repositoryParam } from './address';

export function DirectoryPage() {
  const scope = useSecurityScope();
  const search = useSearch({ from: '/workspace/repositories' }) as DirectorySearch;
  const navigate = useNavigate({ from: '/repositories' });
  const permissions = useQuery(tenantQuery(scope)).data?.permissions ?? [];
  const deleted = useHandoff('repositoryDeleted');
  const gone = Number(useQuery(summaryQuery(scope)).data?.gone ?? 0);
  return (
    <div className="mx-auto w-full max-w-7xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">
      <PageTitle
        title="Repositories"
        actions={
          permissions.includes('SourcesWrite') && (
            <Button asChild variant="outline">
              <Link to="/settings/sources">
                <PlugIcon />
                Manage sources
              </Link>
            </Button>
          )
        }
      >
        Code Corfedo has indexed from your connected sources. Open a repository to browse its code, dependencies and findings.
      </PageTitle>
      {deleted && (
        <p role="status" className="mb-4 text-muted-foreground">
          {deleted}
        </p>
      )}
      {gone > 0 && !search.gone && (
        <p className="mb-4 text-muted-foreground">
          {gone === 1
            ? '1 repository is no longer found on its forge'
            : `${gone.toLocaleString('en-US')} repositories are no longer found on their forge`}{' '}
          and not listed.{' '}
          <Link to="/repositories" search={{ gone: 'true' }} className="font-medium link">
            Show them
          </Link>
        </p>
      )}
      <RepositoryTable
        search={search}
        onSearch={(next, replace = false) => navigate({ search: (previous) => ({ ...previous, ...next }), replace })}
        link={(row, name) => (
          <RowLink to="/repositories/$repository" params={{ repository: repositoryParam(row) }} className="min-w-0 truncate">
            {name}
          </RowLink>
        )}
      />
    </div>
  );
}
