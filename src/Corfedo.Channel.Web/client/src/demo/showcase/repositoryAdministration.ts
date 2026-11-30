import type {
  BrowserIndexBuildData,
  BrowserIndexBuildsData,
  BrowserIndexConfigurationData,
  BrowserIndexConfigurationResponses,
  BrowserRepositoryAccess,
  BrowserRepositoryAccessData,
  BrowserRepositoryAccessResponses,
  BrowserRepositoryBinding,
  BrowserRepositoryConnectionsData,
  BrowserRepositoryConnectionsResponses,
  BrowserRepositoryData,
  BrowserRepositoryDirectoryData,
  BrowserRepositoryDirectoryResponses,
  BrowserRepositoryDirectorySummaryData,
  BrowserRepositoryLookupData,
  BrowserRepositoryResponses,
  BrowserRepositorySecurityCoverageData,
  BrowserRepositoryTenantRoleBinding,
} from '../../api/generated';
import { get, live, type ExampleRoute } from '../example/client';
import { repositoryPermissions } from './access';
import { exampleGroups } from './groups';
import { exampleServiceAccounts } from './serviceAccounts';
import { exampleGitHubSource, exampleSourceIds } from './sources';

/** Workspace roles that reach every repository, held by groups of the example workspace. */
const everyRepository = new Set(['RepositoryAdministrator', 'RepositoryReader', 'SecurityManager']);

function exampleAccess(repositoryId: string): BrowserRepositoryAccess {
  const groups = exampleGroups();
  const bindings: BrowserRepositoryBinding[] = [
    ...groups.flatMap((group) =>
      group.bindings
        .filter(([rows]) => rows.some((row) => row.repositoryId === repositoryId))
        .map(([, role]) => ({ subject: { kind: 'Group' as const, id: group.summary.groupId, name: group.summary.name }, role })),
    ),
    ...exampleServiceAccounts()
      .filter((account) => account.repositoryReaderIds.includes(repositoryId))
      .map((account) => ({
        subject: { kind: 'ServiceAccount' as const, id: account.actorId, name: account.name },
        role: 'Reader' as const,
      })),
  ];
  const tenantRoleBindings: BrowserRepositoryTenantRoleBinding[] = [
    ...groups.flatMap((group) =>
      group.summary.tenantRoles
        .filter((role) => everyRepository.has(role))
        .map((role) => ({ subject: { kind: 'Group' as const, id: group.summary.groupId, name: group.summary.name }, role })),
    ),
    ...exampleServiceAccounts()
      .filter((account) => account.state === 'Active')
      .flatMap((account) =>
        account.tenantRoles.map((role) => ({
          subject: { kind: 'ServiceAccount' as const, id: account.actorId, name: account.name },
          role,
        })),
      ),
  ];
  return {
    repositoryId,
    accessRevision: '42',
    bindings,
    bindingCount: bindings.length,
    tenantRoleBindings,
    tenantRoleBindingCount: tenantRoleBindings.length,
    administratorCount: 4,
    baseRole: 'None',
  };
}

/**
 * The example workspace's view of the demo's repositories. The repositories, their builds and security coverage are the live installation's,
 * seen with the permissions of the example workspace's administrators. Their access, index settings and sources are the example's. The demo
 * imports its repositories from GitHub itself, so an example source's repository list shows all of them.
 */
export const repositoryRoutes = (): ExampleRoute[] => [
  get<BrowserRepositoryDirectoryData, BrowserRepositoryDirectoryResponses>('/web-api/repositories', ({ query, live }) => {
    const params = new URLSearchParams(query.params);
    if (exampleSourceIds.includes(params.get('source') ?? '')) params.delete('source');
    return live(params);
  }),
  live<BrowserRepositoryDirectorySummaryData>('/web-api/repositories/summary'),
  live<BrowserRepositoryLookupData>('/web-api/repository-lookup'),
  get<BrowserRepositoryData, BrowserRepositoryResponses>('/web-api/repositories/{repositoryId}', async ({ live }) => ({
    ...(await live()),
    permissions: repositoryPermissions,
  })),
  live<BrowserIndexBuildsData>('/web-api/repositories/{repositoryId}/builds'),
  live<BrowserIndexBuildData>('/web-api/repositories/{repositoryId}/builds/{buildId}'),
  live<BrowserRepositorySecurityCoverageData>('/web-api/repositories/{repositoryId}/security/coverage'),
  get<BrowserRepositoryAccessData, BrowserRepositoryAccessResponses>('/web-api/repositories/{repositoryId}/access', ({ path }) =>
    exampleAccess(path.repositoryId),
  ),
  get<BrowserIndexConfigurationData, BrowserIndexConfigurationResponses>(
    '/web-api/repositories/{repositoryId}/index-configuration',
    ({ path }) => ({
      repositoryId: path.repositoryId,
      revision: '1',
      refSelector: 'HEAD',
      settings: {
        excludeOverrides: [],
        includeOverrides: [],
        maxFileBytes: 8_388_608,
        maxPartitionBytes: 8_388_608,
        identifierBudgetPerModule: 4096,
        importBudgetPerModule: 4096,
        dependenciesEnabled: true,
        includeDependencyFiles: true,
      },
    }),
  ),
  /** Every demo repository is linked through the example workspace's GitHub organization, which indexes it. */
  get<BrowserRepositoryConnectionsData, BrowserRepositoryConnectionsResponses>('/web-api/repositories/{repositoryId}/connections', () => ({
    connections: [{ ...exampleGitHubSource, provider: 'GitHub', enabled: true, usedForBuilds: true }],
  })),
];
