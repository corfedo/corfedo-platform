import { useMutation, useQuery } from '@tanstack/react-query';
import {
  browserChangeSearchDiagnostics,
  browserSetBaseRepositoryRole,
  type BrowserBaseRepositoryRole,
  type BrowserSearchDiagnosticsSetting,
  type BrowserTenantOverview,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { tenantQuery } from './queries';
import { Failure, Loading, PageTitle } from '../../components/Primitives';
import { CopyButton } from '../../components/corfedo/CodeSnippet';
import { SelectSetting, SettingRow, SettingRows } from '../../components/corfedo/SettingRows';

const roles: { value: BrowserBaseRepositoryRole; label: string }[] = [
  { value: 'None', label: 'None' },
  { value: 'Reader', label: 'Reader on every repository' },
];
const diagnostics: { value: BrowserSearchDiagnosticsSetting; label: string }[] = [
  { value: 'Administrators', label: 'Administrators' },
  { value: 'Everyone', label: 'Every member' },
  { value: 'None', label: 'Nobody' },
];

/** `/settings/workspace`: the workspace's name and ID and its workspace-wide settings as setting rows. */
export function General() {
  const scope = useSecurityScope();
  const query = useQuery(tenantQuery(scope));
  if (query.isPending)
    return (
      <>
        <PageTitle title="General" />
        <Loading>Loading workspace…</Loading>
      </>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="General" />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  const tenant = query.data;
  return (
    <>
      <PageTitle title="General" />
      <SettingRows>
        <SettingRow name="Name" value={<span className="text-foreground">{tenant.name}</span>} />
        <SettingRow
          name="Workspace ID"
          value={<span className="font-mono text-code">{tenant.tenantId}</span>}
          action={<CopyButton text={tenant.tenantId} label="Copy" aria-label="Copy workspace ID" />}
        />
        <BaseRepositoryRoleSetting tenant={tenant} />
        {tenant.searchDiagnostics && <SearchDiagnosticsSetting value={tenant.searchDiagnostics} />}
      </SettingRows>
    </>
  );
}

/** The repository role every person holds on every repository; only administrators change it. */
function BaseRepositoryRoleSetting({ tenant }: { tenant: BrowserTenantOverview }) {
  const scope = useSecurityScope();
  const mutation = useMutation({
    mutationFn: (role: BrowserBaseRepositoryRole) =>
      scope.run((signal) =>
        responseData(
          browserSetBaseRepositoryRole({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: { role, expectedAccessRevision: tenant.accessRevision },
          }),
        ),
      ),
    onSettled: () => (scope.signal.aborted ? undefined : scope.queries.invalidateQueries({ queryKey: scope.key })),
  });
  const write = useWriteAction('SettingsWrite');
  return (
    <SelectSetting
      name="Default repository role"
      value={tenant.baseRepositoryRole}
      options={roles}
      write={write}
      save={mutation}
      description="The role every person has on every repository, in addition to their own access and their groups’."
    />
  );
}

/** Who may open the server timings of a search in Search details. */
function SearchDiagnosticsSetting({ value }: { value: BrowserSearchDiagnosticsSetting }) {
  const scope = useSecurityScope();
  const mutation = useMutation({
    mutationFn: (setting: BrowserSearchDiagnosticsSetting) =>
      scope.run((signal) =>
        responseData(
          browserChangeSearchDiagnostics({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: { setting },
          }),
        ),
      ),
    onSettled: () => (scope.signal.aborted ? undefined : scope.queries.invalidateQueries({ queryKey: scope.key })),
  });
  const write = useWriteAction();
  return (
    <SelectSetting
      name="Search diagnostics"
      value={value}
      options={diagnostics}
      write={write}
      save={mutation}
      description="Who can see where a search spent its time in Search details."
    />
  );
}
