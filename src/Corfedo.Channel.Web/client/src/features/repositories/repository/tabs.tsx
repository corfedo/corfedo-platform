import type { ReactNode } from 'react';
import { Link } from '@tanstack/react-router';
import type { BrowserRepository } from '../../../api/generated';
import { routeTab, routeTabs } from '../../../components/Primitives';
import { cn } from '@/lib/utils';
import { repositoryParamOf } from '../address';
import { browsable, useRepositoryFrame, type RepositoryFrame } from './context';

/** The management tabs both frames show, by the caller's repository permissions. */
export type ManagementTab = 'processing' | 'access' | 'settings';

const paths = {
  shared: {
    processing: '/repositories/$repository/processing',
    access: '/repositories/$repository/access',
    settings: '/repositories/$repository/settings',
  },
  settings: {
    processing: '/settings/repositories/$repositoryId/processing',
    access: '/settings/repositories/$repositoryId/access',
    settings: '/settings/repositories/$repositoryId/settings',
  },
} as const;

/** The management tabs the caller's repository permissions open: Processing with IndexingRead, Access with AdministrationRead and Settings with either write. */
export function managementTabs(permissions: readonly string[]): ManagementTab[] {
  return [
    permissions.includes('IndexingRead') && ('processing' as const),
    permissions.includes('AdministrationRead') && ('access' as const),
    (permissions.includes('IndexingWrite') || permissions.includes('AdministrationWrite')) && ('settings' as const),
  ].filter((tab) => !!tab);
}

const tabLabels: Record<ManagementTab, string> = { processing: 'Processing', access: 'Access', settings: 'Settings' };

/** A link to one of the repository's management tabs in the frame the page is shown in. */
export function TabLink({
  repository,
  tab,
  className,
  children,
}: {
  repository: BrowserRepository;
  tab: ManagementTab;
  className?: string;
  children: ReactNode;
}) {
  const frame = useRepositoryFrame();
  return frame === 'shared' ? (
    <Link to={paths.shared[tab]} params={{ repository: repositoryParamOf(repository) }} className={className}>
      {children}
    </Link>
  ) : (
    <Link to={paths.settings[tab]} params={{ repositoryId: repository.repositoryId }} className={className}>
      {children}
    </Link>
  );
}

/**
 * The repository's route tabs. The shared page has Overview, Code, Dependencies (with DependenciesRead) and Security (with SecurityRead), then the management tabs unless they live on the details page
 * under Settings (`management` false); the details page has its own Overview and the management tabs.
 */
export function RepositoryTabs({
  repository,
  frame,
  management,
}: {
  repository: BrowserRepository;
  frame: RepositoryFrame;
  management: boolean;
}) {
  const params = { repository: repositoryParamOf(repository) };
  const ids = { repositoryId: repository.repositoryId };
  return (
    <nav aria-label="Repository" className={cn(routeTabs, '-mt-2 mb-6')}>
      {frame === 'shared' ? (
        <>
          <Link to="/repositories/$repository" params={params} activeOptions={{ exact: true }} className={routeTab}>
            Overview
          </Link>
          {browsable(repository) ? (
            <Link to="/repositories/$repository/code/$" params={{ ...params, _splat: '' }} className={routeTab}>
              Code
            </Link>
          ) : (
            <span
              aria-disabled="true"
              title="Available once the repository is indexed"
              className={cn(routeTab, 'cursor-not-allowed opacity-60 hover:text-muted-foreground')}
            >
              Code
            </span>
          )}
          {repository.permissions.includes('DependenciesRead') && (
            <Link to="/repositories/$repository/dependencies" params={params} className={routeTab}>
              Dependencies
            </Link>
          )}
          {repository.permissions.includes('SecurityRead') && (
            <Link to="/repositories/$repository/security" params={params} className={routeTab}>
              Security
            </Link>
          )}
        </>
      ) : (
        <Link to="/settings/repositories/$repositoryId" params={ids} activeOptions={{ exact: true }} className={routeTab}>
          Overview
        </Link>
      )}
      {management &&
        managementTabs(repository.permissions).map((tab) =>
          frame === 'shared' ? (
            <Link key={tab} to={paths.shared[tab]} params={params} className={routeTab}>
              {tabLabels[tab]}
            </Link>
          ) : (
            <Link key={tab} to={paths.settings[tab]} params={ids} className={routeTab}>
              {tabLabels[tab]}
            </Link>
          ),
        )}
    </nav>
  );
}
