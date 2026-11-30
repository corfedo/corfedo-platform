import type { ReactNode } from 'react';
import { getRouteApi } from '@tanstack/react-router';
import { ContextPage, NewContextPage } from './ContextPage';
import { AccountContextsPage, WorkspaceContextsPage } from './ContextsPage';

// Route components of the context pages, loaded as one chunk. Account pages have no settings layout and bring their own width.
const accountContext = getRouteApi('/workspace/account/contexts/$contextId');
const workspaceContext = getRouteApi('/workspace/settings/contexts/$contextId');

function Account({ children }: { children: ReactNode }) {
  return <div className="mx-auto w-full max-w-5xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">{children}</div>;
}

export function AccountContexts() {
  return (
    <Account>
      <AccountContextsPage />
    </Account>
  );
}
export function NewAccountContext() {
  return (
    <Account>
      <NewContextPage base="/account/contexts" />
    </Account>
  );
}
export function AccountContext() {
  const { contextId } = accountContext.useParams();
  return (
    <Account>
      <ContextPage key={contextId} base="/account/contexts" contextId={contextId} />
    </Account>
  );
}
export function WorkspaceContexts() {
  return <WorkspaceContextsPage />;
}
export function NewWorkspaceContext() {
  return <NewContextPage base="/settings/contexts" />;
}
export function WorkspaceContext() {
  const { contextId } = workspaceContext.useParams();
  return <ContextPage key={contextId} base="/settings/contexts" contextId={contextId} />;
}
