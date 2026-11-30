import type { BrowserSession } from '../../api/generated';
import { SecurityScope, type SecurityOptions, type SessionLost, type WritePolicy } from '../../app/security';
import { accessRoutes, exampleWorkspace } from '../showcase/access';
import { aiSettingsRoutes } from '../showcase/aiSettings';
import { auditRoutes } from '../showcase/audit';
import { conversationRoutes } from '../showcase/conversations';
import { contextRoutes } from '../showcase/contexts';
import { groupRoutes } from '../showcase/groups';
import { integrationRoutes } from '../showcase/integrations';
import { repositoryRoutes } from '../showcase/repositoryAdministration';
import { runRoutes } from '../showcase/runs';
import { serviceAccountRoutes } from '../showcase/serviceAccounts';
import { settingsRoutes } from '../showcase/settings';
import { provisioningRoutes } from '../showcase/provisioning';
import { signInRoutes } from '../showcase/signin';
import { sourceRoutes } from '../showcase/sources';
import { exampleClient } from './client';

/** The public demo's write policy: final actions are shown, disabled with this reason. */
export const demoWrites = { allowed: false, reason: 'Not available in the public demo.' } satisfies WritePolicy;

/** Every read the example workspace answers. */
export const exampleRoutes = () =>
  [
    accessRoutes,
    aiSettingsRoutes,
    auditRoutes,
    contextRoutes,
    conversationRoutes,
    groupRoutes,
    integrationRoutes,
    repositoryRoutes,
    runRoutes,
    serviceAccountRoutes,
    settingsRoutes,
    signInRoutes,
    provisioningRoutes,
    sourceRoutes,
  ].flatMap((routes) => routes());

/** The example workspace's scope for the session: its own workspace, cache and client, read-only. */
export function exampleScope(session: BrowserSession, lost: SessionLost, liveFetch?: typeof fetch) {
  return new SecurityScope(session, exampleWorkspace, lost, {
    client: exampleClient(exampleRoutes(), demoWrites.reason, liveFetch),
    writes: demoWrites,
  });
}

/**
 * The public demo build's security: the visitor's workspace refuses the final actions behind the write hook (the backend authorizes every
 * write itself), and Settings shows the example workspace.
 */
export const demoSecurity: SecurityOptions = { live: { writes: demoWrites }, example: (session, lost) => exampleScope(session, lost) };
