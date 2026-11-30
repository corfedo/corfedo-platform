import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { PlusIcon } from 'lucide-react';
import { useSecurityScope } from '../../app/context';
import { Failure, Loading, PageTitle } from '../../components/Primitives';
import { DataTable, RowLink } from '../../components/corfedo/DataTable';
import { formatDateTime } from '../../lib/time';
import { ProviderIcon } from './AddProviderPages';
import { profilesUsing, providerState, testFailureShort } from './model';
import { managedProfilesQuery, providersQuery } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';

/** `/settings/ai/providers`: the workspace's connections to model providers. */
export function ProvidersPage() {
  const scope = useSecurityScope();
  const query = useQuery(providersQuery(scope));
  const profiles = useQuery(managedProfilesQuery(scope));
  const add = (
    <Button asChild>
      <Link to="/settings/ai/providers/new">
        <PlusIcon aria-hidden="true" />
        Add provider
      </Link>
    </Button>
  );
  const empty = query.data?.providers.length === 0;
  return (
    <>
      <PageTitle title="Providers" actions={!empty && query.data ? add : undefined}>
        The AI services that answer members’ questions, such as Anthropic or OpenAI. Each profile uses one.
      </PageTitle>
      {empty ? (
        <div className="grid justify-items-start gap-3">
          <p>No provider yet. Add one, then create a profile, so members can ask questions. Search and coding agents work without it.</p>
          {add}
        </div>
      ) : (
        <DataTable
          caption="Providers"
          rows={query.data?.providers}
          rowKey={(provider) => provider.providerConnectionId}
          empty={null}
          pending={
            query.isError ? <Failure error={query.error} retry={() => void query.refetch()} /> : <Loading>Loading providers…</Loading>
          }
          columns={[
            {
              header: 'Provider',
              primary: true,
              wrap: true,
              cell: (provider) => (
                <span className="inline-flex items-center gap-2">
                  <ProviderIcon kind={provider.kind} className="size-4" />
                  <RowLink
                    to="/settings/ai/providers/$providerId"
                    params={{ providerId: provider.providerConnectionId }}
                    className="font-medium"
                  >
                    {provider.name}
                  </RowLink>
                </span>
              ),
            },
            {
              header: 'State',
              cell: (provider) => {
                const state = providerState(provider);
                return (
                  <Badge variant={state.tone === 'warning' ? 'warning' : state.tone === 'success' ? 'success' : 'default'}>
                    {state.label}
                  </Badge>
                );
              },
            },
            {
              header: 'Last test',
              type: 'date',
              cell: (provider) =>
                provider.lastTest
                  ? [formatDateTime(provider.lastTest.testedAt), provider.lastTest.failure && testFailureShort[provider.lastTest.failure]]
                      .filter(Boolean)
                      .join(' · ')
                  : 'Never',
            },
            { header: 'Models', type: 'number', cell: (provider) => (provider.modelsListedAt ? provider.models.length : '—') },
            {
              header: 'Used by',
              muted: true,
              cell: (provider) => {
                if (!profiles.data) return '—';
                const count = profilesUsing(profiles.data.profiles, provider.providerConnectionId).length;
                return count === 0 ? 'No profile' : `${count} ${count === 1 ? 'profile' : 'profiles'}`;
              },
            },
          ]}
        />
      )}
    </>
  );
}
