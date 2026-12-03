import { useEffect, useRef, useState, type ComponentType } from 'react';
import { Link, useNavigate, useRouterState } from '@tanstack/react-router';
import { useQuery } from '@tanstack/react-query';
import {
  ActivityIcon,
  ArrowLeftIcon,
  CheckIcon,
  BoxesIcon,
  ChevronsUpDownIcon,
  EllipsisIcon,
  FolderGit2Icon,
  KeyboardIcon,
  KeyRoundIcon,
  LayoutGridIcon,
  LogOutIcon,
  MonitorIcon,
  MoonIcon,
  PlugIcon,
  PlusIcon,
  SearchCodeIcon,
  SearchIcon,
  SettingsIcon,
  ShieldCheckIcon,
  SunIcon,
} from 'lucide-react';
import type { BrowserSession } from '../../api/generated';
import { useSecurityScope } from '../context';
import type { SecurityScope } from '../security';
import { useTheme, type ThemeChoice } from '../theme';
import { tenantQuery } from '../../features/access/queries';
import { clientAccessQuery } from '../../features/connect/queries';
import { recentQuery } from '../../features/conversations/data/queries';
import { settingsGroups, type SettingsSection } from '../../features/settings/sections';
import { ConversationMenu } from '../../features/conversations/list/ConversationMenu';
import { RunningDot, runningRefresh } from '../../features/conversations/list/RunningDot';
import { runScopes } from '../../features/runs/model';
import { traceLevelsQuery } from '../../features/runs/queries';
import { Brand } from '../../components/Primitives';
import { cn } from '@/lib/utils';
import { ResizeHandle, usePanelWidth } from '../../components/corfedo/ResizeHandle';
import { useScrollEdges } from '@/hooks/use-scroll-edges';
import { CommandPalette } from './palette/CommandPalette';
import { ShortcutsDialog } from './palette/ShortcutsDialog';
import { accountIdentity } from './account';
import { focusesPrimaryInput, opensPalette, paletteKeys } from './palette/shortcuts';
import {
  Sidebar,
  SidebarContent,
  SidebarFooter,
  SidebarGroup,
  SidebarGroupContent,
  SidebarGroupLabel,
  SidebarHeader,
  SidebarMenu,
  SidebarMenuAction,
  SidebarMenuButton,
  SidebarMenuItem,
  SidebarTrigger,
  useSidebar,
} from '@/components/ui/sidebar';
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuGroup,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';

/**
 * `settings`: the scope whose workspace Settings shows, and the heading of its sections when that is not the session's workspace. `section`:
 * a section below the recent conversations.
 */
type ShellActions = {
  session: BrowserSession;
  settings: { scope: SecurityScope; heading?: string };
  section?: ComponentType;
  logout: () => void;
};

/** Expanded sidebar width; the icon rail is 48 px. */
export const sidebarBounds = { initial: 256, min: 208, max: 400 };

const sections = [
  { to: '/search', label: 'Code search', icon: SearchCodeIcon },
  { to: '/repositories', label: 'Repositories', icon: FolderGit2Icon },
  { to: '/security', label: 'Security', icon: ShieldCheckIcon },
] as const;

export function AppSidebar({ session, settings: { scope: settings, heading }, section: Section, logout }: ShellActions) {
  const scope = useSecurityScope();
  const tenant = useQuery(tenantQuery(scope));
  const path = useRouterState({ select: (state) => state.location.pathname });
  const href = useRouterState({ select: (state) => state.location.href });
  // Back to the workspace returns to the last page outside Settings.
  const origin = useRef('/');
  const inSettings = path === '/settings' || path.startsWith('/settings/');
  useEffect(() => {
    if (!inSettings) origin.current = href;
  }, [inSettings, href]);
  const runs = runScopes(useQuery(traceLevelsQuery(scope)).data?.access);
  // The Settings sections are those of the workspace Settings shows, read through its scope's cache.
  const administered = useQuery(tenantQuery(settings), settings.queries).data?.permissions;
  const groups = settingsGroups(administered ?? [], runScopes(useQuery(traceLevelsQuery(settings), settings.queries).data?.access).all);
  // Connect has nothing to set up while the workspace turns off both coding agents and the API.
  const access = useQuery(clientAccessQuery(scope)).data;
  const connectable = !access || access.mcpEnabled || access.apiEnabled;
  const { state, isMobile, setOpenMobile, openOverlay, setOpenOverlay } = useSidebar();
  // Navigating closes the overlay sidebar.
  useEffect(() => {
    setOpenOverlay(false);
  }, [path, setOpenOverlay]);
  const { width, setWidth, reset } = usePanelWidth('sidebar', sidebarBounds);
  const [palette, setPalette] = useState(false);
  const list = useScrollEdges<HTMLDivElement>();
  const showPalette = () => {
    if (isMobile) setOpenMobile(false);
    setOpenOverlay(false);
    setPalette(true);
  };
  useGlobalShortcuts(showPalette);
  return (
    <>
      <Sidebar variant="inset" collapsible="icon">
        <SidebarHeader className="gap-1">
          <div className="flex h-10 items-center justify-between gap-2 pl-2 group-data-[collapsible=icon]:justify-center group-data-[collapsible=icon]:pl-0">
            <Link to="/" aria-label="Corfedo home" className="rounded-md group-data-[collapsible=icon]:hidden">
              <Brand className="h-6 w-auto" />
            </Link>
            <SidebarTrigger className="max-md:hidden" />
          </div>
          <SidebarMenu>
            {inSettings && (
              <SidebarMenuItem>
                <BackToWorkspace workspace={scope.tenant!.name} back={origin.current} />
              </SidebarMenuItem>
            )}
            {!session.singleTenant && (
              <SidebarMenuItem>
                <WorkspaceSwitcher session={session} />
              </SidebarMenuItem>
            )}
            <SidebarMenuItem>
              <SidebarMenuButton
                tooltip={`Search or jump to… (${paletteKeys})`}
                onClick={showPalette}
                className="border bg-background text-muted-foreground shadow-xs group-data-[collapsible=icon]:border-0 group-data-[collapsible=icon]:shadow-none"
              >
                <SearchIcon />
                <span>Search or jump to…</span>
                <kbd className="ml-auto rounded-xs border px-1 font-mono text-xs group-data-[collapsible=icon]:hidden">{paletteKeys}</kbd>
              </SidebarMenuButton>
            </SidebarMenuItem>
          </SidebarMenu>
        </SidebarHeader>
        {inSettings ? (
          <SettingsNavigation sections={groups} heading={heading} path={path} />
        ) : (
          <SidebarContent ref={list} className="scroll-edges">
            <SidebarGroup>
              <SidebarGroupContent>
                <SidebarMenu>
                  <SidebarMenuItem>
                    <SidebarMenuButton asChild tooltip="Ask Corfedo AI">
                      <Link to="/" activeOptions={{ exact: true }}>
                        <PlusIcon />
                        Ask Corfedo AI
                      </Link>
                    </SidebarMenuButton>
                  </SidebarMenuItem>
                  {sections.map((section) => (
                    <SidebarMenuItem key={section.to}>
                      <SidebarMenuButton asChild tooltip={section.label}>
                        <Link to={section.to}>
                          <section.icon />
                          {section.label}
                        </Link>
                      </SidebarMenuButton>
                    </SidebarMenuItem>
                  ))}
                  {runs.mine && (
                    <SidebarMenuItem>
                      <SidebarMenuButton asChild tooltip="AI traces">
                        <Link to="/traces">
                          <ActivityIcon />
                          AI traces
                        </Link>
                      </SidebarMenuButton>
                    </SidebarMenuItem>
                  )}
                </SidebarMenu>
              </SidebarGroupContent>
            </SidebarGroup>
            <RecentThreads />
            {Section && <Section />}
          </SidebarContent>
        )}
        <SidebarFooter>
          <SidebarMenu>
            {connectable && !inSettings && (
              <SidebarMenuItem>
                <SidebarMenuButton asChild tooltip="Connect" isActive={path.startsWith('/connect')}>
                  <Link to="/connect">
                    <PlugIcon />
                    Connect
                  </Link>
                </SidebarMenuButton>
              </SidebarMenuItem>
            )}
            {groups.length > 0 && !inSettings && (
              <SidebarMenuItem>
                <SidebarMenuButton asChild tooltip="Settings">
                  <Link to="/settings">
                    <SettingsIcon />
                    Settings
                  </Link>
                </SidebarMenuButton>
              </SidebarMenuItem>
            )}
            <SidebarMenuItem>
              <UserMenu session={session} logout={logout} admin={tenant.data?.permissions.includes('MembersRead') ?? false} />
            </SidebarMenuItem>
          </SidebarMenu>
        </SidebarFooter>
      </Sidebar>
      <CommandPalette open={palette} onOpenChange={setPalette} settings={groups} inSettings={inSettings} />
      {state === 'expanded' && (
        <div data-sidebar-keep className={cn('fixed inset-y-0 left-(--sidebar-width) w-0 max-md:hidden', openOverlay ? 'z-40' : 'z-20')}>
          <ResizeHandle label="Resize sidebar" edge="end" width={width} bounds={sidebarBounds} onResize={setWidth} onReset={reset} />
        </div>
      )}
    </>
  );
}

/** Leaves Settings for `back`, the last page outside it. */
function BackToWorkspace({ workspace, back }: { workspace: string; back: string }) {
  const navigate = useNavigate();
  return (
    <SidebarMenuButton asChild tooltip={`Back to ${workspace}`}>
      <a
        href={back}
        onClick={(event) => {
          if (!event.metaKey && !event.ctrlKey && !event.shiftKey) {
            event.preventDefault();
            void navigate({ href: back });
          }
        }}
      >
        <ArrowLeftIcon />
        <span className="truncate">Back to {workspace}</span>
      </a>
    </SidebarMenuButton>
  );
}

/**
 * The sidebar's content inside Settings: the overview and the groups of sections the
 * actor may manage. With a `heading`, the overview sits under it. The current section scrolls into view when it opens or the sections load.
 */
function SettingsNavigation({ sections, heading, path }: { sections: ReturnType<typeof settingsGroups>; heading?: string; path: string }) {
  const content = useScrollEdges<HTMLDivElement>();
  // The groups are rebuilt on every render; their count changes only when the sections load or the actor's permissions change.
  const count = sections.reduce((total, group) => total + group.sections.length, 0);
  useEffect(() => {
    const list = content.current,
      current = list?.querySelector<HTMLElement>('[aria-current="page"]');
    if (!list || !current) return;
    // The item stops a little clear of the edge, so the row above or below shows that the list continues.
    const box = list.getBoundingClientRect(),
      item = current.getBoundingClientRect(),
      clear = 16;
    if (item.top < box.top + clear) list.scrollTop -= box.top + clear - item.top;
    else if (item.bottom > box.bottom - clear) list.scrollTop += item.bottom - (box.bottom - clear);
  }, [path, count]);
  const overview = (
    <SidebarMenuItem>
      <SidebarMenuButton asChild tooltip="Overview">
        <Link to="/settings" activeOptions={{ exact: true }}>
          <LayoutGridIcon />
          Overview
        </Link>
      </SidebarMenuButton>
    </SidebarMenuItem>
  );
  return (
    <SidebarContent ref={content} className="scroll-edges">
      <nav aria-label="Settings" className="contents">
        {!heading && (
          <SidebarGroup>
            <SidebarGroupContent>
              <SidebarMenu>{overview}</SidebarMenu>
            </SidebarGroupContent>
          </SidebarGroup>
        )}
        {heading && (
          <SidebarGroup>
            <SidebarGroupLabel>{heading}</SidebarGroupLabel>
            <SidebarGroupContent>
              <SidebarMenu>{overview}</SidebarMenu>
            </SidebarGroupContent>
          </SidebarGroup>
        )}
        {sections.map((group) => (
          <SidebarGroup key={group.label}>
            <SidebarGroupLabel>{group.label}</SidebarGroupLabel>
            <SidebarGroupContent>
              <SidebarMenu>
                {group.sections.map((section) => (
                  <SidebarMenuItem key={section.to}>
                    <SidebarMenuButton asChild tooltip={section.label}>
                      <SectionLink section={section} />
                    </SidebarMenuButton>
                  </SidebarMenuItem>
                ))}
              </SidebarMenu>
            </SidebarGroupContent>
          </SidebarGroup>
        ))}
      </nav>
    </SidebarContent>
  );
}

function SectionLink({ section, ...props }: { section: SettingsSection }) {
  const content = (
    <>
      <section.icon />
      {section.label}
    </>
  );
  return (
    <Link {...props} to={section.to}>
      {content}
    </Link>
  );
}

/** Ctrl/⌘ K opens the palette; `/` focuses the page's primary input (marked `data-primary-input`) when the page has one. */
function useGlobalShortcuts(showPalette: () => void) {
  const show = useRef(showPalette);
  show.current = showPalette;
  useEffect(() => {
    const keydown = (event: KeyboardEvent) => {
      if (opensPalette(event)) {
        event.preventDefault();
        show.current();
        return;
      }
      if (!focusesPrimaryInput(event)) return;
      const input = document.querySelector<HTMLElement>('[data-primary-input]');
      if (input) {
        event.preventDefault();
        input.focus();
      }
    };
    document.addEventListener('keydown', keydown);
    return () => document.removeEventListener('keydown', keydown);
  }, []);
}

/** The most recently active threads, each with a menu to rename or delete it; a running one shows a dot until its answer ends. */
function RecentThreads() {
  const scope = useSecurityScope();
  const recent = useQuery({
    ...recentQuery(scope),
    refetchInterval: (query) => (query.state.data?.conversations.some((item) => item.running) ? runningRefresh : false),
  });
  const threads = recent.data?.conversations ?? [];
  return (
    <SidebarGroup className="group-data-[collapsible=icon]:hidden">
      <SidebarGroupLabel>Recent conversations</SidebarGroupLabel>
      <SidebarGroupContent>
        <SidebarMenu>
          {threads.map((thread) => (
            <SidebarMenuItem key={thread.conversationId}>
              <SidebarMenuButton asChild size="sm">
                <Link to="/threads/$threadId" params={{ threadId: thread.conversationId }}>
                  {thread.running && <RunningDot />}
                  <span>{thread.title}</span>
                </Link>
              </SidebarMenuButton>
              <ConversationMenu conversation={thread}>
                <SidebarMenuAction showOnHover aria-label={`Actions for ${thread.title}`}>
                  <EllipsisIcon />
                </SidebarMenuAction>
              </ConversationMenu>
            </SidebarMenuItem>
          ))}
          {recent.isError && <p className="px-2 py-1 text-sm text-muted-foreground">Recent conversations could not be loaded.</p>}
          {recent.data && threads.length === 0 && <p className="px-2 py-1 text-sm text-muted-foreground">No conversations yet.</p>}
          {threads.length > 0 && (
            <SidebarMenuItem>
              <SidebarMenuButton asChild size="sm" className="text-muted-foreground">
                <Link to="/threads" activeOptions={{ exact: true }}>
                  <span>All conversations</span>
                </Link>
              </SidebarMenuButton>
            </SidebarMenuItem>
          )}
        </SidebarMenu>
      </SidebarGroupContent>
    </SidebarGroup>
  );
}

// Each workspace is served on its own origin, where the browser signs in once.
function WorkspaceSwitcher({ session }: { session: BrowserSession }) {
  const scope = useSecurityScope();
  const current = scope.tenant!;
  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <SidebarMenuButton size="lg" aria-label="Switch workspace" tooltip={current.name}>
          <span
            className="grid size-6 shrink-0 place-items-center rounded-sm bg-primary-container text-xs font-semibold text-primary-container-foreground"
            aria-hidden="true"
          >
            {current.name.slice(0, 1).toUpperCase()}
          </span>
          <span className="min-w-0 flex-1 truncate font-medium">
            <span className="sr-only">Current workspace: </span>
            {current.name}
          </span>
          <ChevronsUpDownIcon className="ml-auto text-muted-foreground" />
        </SidebarMenuButton>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="start" className="w-64">
        <DropdownMenuLabel className="text-xs text-muted-foreground">Your workspaces</DropdownMenuLabel>
        <DropdownMenuGroup>
          {session.workspaces.map((item) => (
            <DropdownMenuItem key={item.tenantId} asChild>
              <a href={item.origin}>
                <span className="truncate">{item.name}</span>
                {item.tenantId === current.tenantId && <CheckIcon className="ml-auto" aria-hidden="true" />}
              </a>
            </DropdownMenuItem>
          ))}
        </DropdownMenuGroup>
        {session.finderOrigin && (
          <DropdownMenuItem asChild>
            <a href={session.finderOrigin}>Other workspace…</a>
          </DropdownMenuItem>
        )}
      </DropdownMenuContent>
    </DropdownMenu>
  );
}

const themes: { value: ThemeChoice; label: string; icon: typeof SunIcon }[] = [
  { value: 'system', label: 'System', icon: MonitorIcon },
  { value: 'light', label: 'Light', icon: SunIcon },
  { value: 'dark', label: 'Dark', icon: MoonIcon },
];

function UserMenu({ session, logout, admin }: { session: BrowserSession; logout: () => void; admin: boolean }) {
  const { choice, setChoice } = useTheme();
  const account = accountIdentity(session);
  const role = admin ? 'Administrator' : 'Member';
  const [shortcuts, setShortcuts] = useState(false);
  const trigger = useRef<HTMLButtonElement>(null);
  return (
    <>
      <DropdownMenu>
        <DropdownMenuTrigger asChild>
          <SidebarMenuButton ref={trigger} size="lg" aria-label="Account menu" tooltip={account.label}>
            <span className="grid size-6 shrink-0 place-items-center rounded-full bg-muted text-xs font-semibold" aria-hidden="true">
              {account.initials}
            </span>
            <span className="grid min-w-0 leading-tight">
              <span className="truncate font-medium">{account.label}</span>
              <span className="truncate text-xs text-muted-foreground">{role}</span>
            </span>
            <ChevronsUpDownIcon className="ml-auto text-muted-foreground" />
          </SidebarMenuButton>
        </DropdownMenuTrigger>
        <DropdownMenuContent side="top" align="start" className="w-60">
          <DropdownMenuLabel className="grid gap-0.5 font-normal">
            <span className="font-medium wrap-anywhere">{account.label}</span>
            {session.email && session.email !== account.label && (
              <span className="text-xs break-all text-muted-foreground">{session.email}</span>
            )}
            <span className="text-xs text-muted-foreground">{role}</span>
          </DropdownMenuLabel>
          <DropdownMenuSeparator />
          <DropdownMenuLabel className="text-xs text-muted-foreground">Theme</DropdownMenuLabel>
          <DropdownMenuRadioGroup value={choice} onValueChange={(value) => setChoice(value as ThemeChoice)}>
            {themes.map((theme) => (
              <DropdownMenuRadioItem key={theme.value} value={theme.value} onSelect={(event) => event.preventDefault()}>
                <theme.icon className="text-muted-foreground" />
                {theme.label}
              </DropdownMenuRadioItem>
            ))}
          </DropdownMenuRadioGroup>
          <DropdownMenuSeparator />
          <DropdownMenuItem asChild>
            <Link to="/account/connections">
              <KeyRoundIcon />
              Connections
            </Link>
          </DropdownMenuItem>
          <DropdownMenuItem asChild>
            <Link to="/account/contexts">
              <BoxesIcon />
              Your contexts
            </Link>
          </DropdownMenuItem>
          <DropdownMenuItem onSelect={() => setShortcuts(true)}>
            <KeyboardIcon />
            Keyboard shortcuts
          </DropdownMenuItem>
          <DropdownMenuItem onSelect={logout}>
            <LogOutIcon />
            Sign out
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
      <ShortcutsDialog open={shortcuts} onOpenChange={setShortcuts} returnFocus={trigger} />
    </>
  );
}
