import { lazy, Suspense, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link, useRouteContext } from '@tanstack/react-router';
import type { BrowserContext } from '../../api/generated';
import { useSecurityScope } from '../../app/context';
import { recentQuery } from '../../features/conversations/data/queries';
import { ContextSearch } from '../../features/contexts/search';
import {
  SidebarGroup,
  SidebarGroupContent,
  SidebarGroupLabel,
  SidebarMenu,
  SidebarMenuButton,
  SidebarMenuItem,
} from '@/components/ui/sidebar';

/**
 * The frame of the example workspace's Settings pages: a line that says they show example data, above the page. Search does not know the
 * example workspace's contexts, so "Search in this context" searches a context's repositories by name.
 */
export function ExampleFrame({ children }: { children: ReactNode }) {
  const name = useSecurityScope().tenant?.name;
  // The page gets the height under the line, so pages that fill the frame with `h-full` end at its bottom.
  return (
    <ContextSearch.Provider value={repositorySearch}>
      <div className="flex h-full flex-col">
        <p
          data-corfedo-demo
          className="flex shrink-0 flex-wrap items-center gap-x-2 gap-y-1 border-b px-6 py-2 text-sm text-muted-foreground max-sm:px-4"
        >
          <span className="rounded-sm border px-1.5 py-0.5 text-xs font-medium">Example data</span>
          {name} is an example company that shows how a team runs Corfedo.
        </p>
        <div className="min-h-0 flex-1">{children}</div>
      </div>
    </ContextSearch.Provider>
  );
}

/** A search for the repositories of an example context. */
export function repositorySearch(entry: BrowserContext) {
  const names = entry.repositories.map((row) => `${row.forgeHost}/${row.name}`.replace(/[.*+?^${}()|[\]\\/]/g, '\\$&'));
  return `repo:^(${names.join('|')})$`;
}

const ThreadPage = lazy(async () => {
  const { ThreadPage } = await import('../../features/conversations/thread/ThreadPage');
  return {
    default: () => (
      <ThreadPage
        options={{
          note: (
            <>
              This is an example conversation. Start your own with{' '}
              <Link to="/" className="link">
                Ask Corfedo AI
              </Link>
              .
            </>
          ),
          deletable: false,
        }}
      />
    ),
  };
});

/** An example conversation: read-only and without Delete. Its runs open on the trace page, in the example scope (`run` in parts.ts). */
export function ExampleThread() {
  return (
    <Suspense>
      <ThreadPage />
    </Suspense>
  );
}

/** The sidebar's list of the example workspace's conversations, read through its scope's cache. */
export function ExampleThreads() {
  const example = useRouteContext({ from: '__root__' }).security.example;
  const threads = useQuery({ ...recentQuery(example!), enabled: !!example }, example?.queries).data?.conversations ?? [];
  if (threads.length === 0) return null;
  return (
    <SidebarGroup className="group-data-[collapsible=icon]:hidden">
      <SidebarGroupLabel>Example conversations</SidebarGroupLabel>
      <SidebarGroupContent>
        <SidebarMenu>
          {threads.map((thread) => (
            <SidebarMenuItem key={thread.conversationId}>
              <SidebarMenuButton asChild size="sm">
                <Link to="/threads/$threadId" params={{ threadId: thread.conversationId }}>
                  <span>{thread.title}</span>
                </Link>
              </SidebarMenuButton>
            </SidebarMenuItem>
          ))}
        </SidebarMenu>
      </SidebarGroupContent>
    </SidebarGroup>
  );
}
