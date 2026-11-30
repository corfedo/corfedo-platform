import { useCallback, useEffect, useRef, useState } from 'react';
import { RouterProvider } from '@tanstack/react-router';
import {
  browserFindWorkspace,
  browserLogout,
  browserSession,
  browserSetupStatus,
  browserSignIn,
  type BrowserSession,
  type BrowserSignIn,
} from '../api/generated';
import { BrowserError, browserClient, NetworkError, responseData } from '../api/http';
import { connectivity, unreachableStatuses } from './connectivity';
import { ConnectionBanner } from './shell/ConnectionBanner';
import { BrowserSecurity, currentPath, type NetworkRefusal, type SecurityOptions } from './security';
import { appRouter, preloadPages, type AppRouter, type RouterParts } from './router';
import {
  currentWorkspace,
  rememberedWorkspace,
  rememberWorkspace,
  returnedSignIn,
  signInFailureMessages,
  signInHref,
  type SignInFailureReason,
} from './tenants';
import { isTenantSlug } from '../routes/search';
import { Brand, Failure, Loading, Status } from '../components/Primitives';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';

// Read at startup, before the router sees the address.
const returnedReason = returnedSignIn().reason;

/**
 * How a browser without a session signs in. `automatic` returns the login to go to instead of showing the sign-in page, given the reason
 * of a sign-in that just failed and the current path; `failure` replaces the message of a failed sign-in. The product shows the sign-in page.
 */
export type SignInPolicy = {
  automatic?: (signIn: BrowserSignIn, returned: SignInFailureReason | undefined, path: string) => string | undefined;
  failure?: string;
};
/** What an entry point adds to the application: security options loaded when a session starts, the sign-in policy and router parts. */
export type AppParts = { security?: () => Promise<SecurityOptions>; signIn?: SignInPolicy; router?: RouterParts };

type Destination = (session: BrowserSession) => string | undefined;
type Ready = { kind: 'ready'; session: BrowserSession; security: BrowserSecurity; router: AppRouter };
// A workspace host without a session shows its sign-in page; the finder host of a multi-tenant installation serves no session.
// A workspace whose network allowlist refuses this browser's address shows that instead of the application; the session is kept for Sign out.
type View =
  | Ready
  | { kind: 'loading' }
  | { kind: 'guest'; signIn: BrowserSignIn }
  | { kind: 'finder' }
  | { kind: 'error'; error: unknown }
  | { kind: 'blocked'; address?: string; workspace?: string };
export function App({ parts }: { parts: AppParts }) {
  const [view, setView] = useState<View>({ kind: 'loading' });
  const current = useRef<Ready | undefined>(undefined);
  const refreshRequest = useRef<AbortController | undefined>(undefined);
  const channel = useRef<BroadcastChannel | undefined>(undefined);
  const logoutBusy = useRef(false);
  const refreshRef = useRef<(destination?: Destination) => Promise<void>>(async () => {});
  const logoutRef = useRef<() => Promise<void>>(async () => {});
  const loseSession = useCallback((refused?: NetworkRefusal) => {
    if (refused && current.current) {
      setView({ kind: 'blocked', address: refused.address, workspace: currentWorkspace(current.current.session)?.name });
      return;
    }
    current.current?.security.dispose();
    current.current = undefined;
    setView({ kind: 'loading' });
    void refreshRef.current();
  }, []);
  const refresh = useCallback(
    async (destination?: Destination) => {
      refreshRequest.current?.abort();
      const request = new AbortController();
      refreshRequest.current = request;
      try {
        const session = await responseData(browserSession({ client: browserClient, signal: request.signal }));
        const options = await parts.security?.();
        request.signal.throwIfAborted();
        const previous = current.current;
        if (
          previous &&
          previous.session.securityContext === session.securityContext &&
          JSON.stringify(previous.session.workspaces) === JSON.stringify(session.workspaces)
        ) {
          await navigate(previous.router, session, destination);
          return;
        }
        previous?.security.dispose();
        // Each browser history wraps window.history; the previous router's history is removed before the new router is
        // created, so the new router's navigation is not also handled by the previous router with the previous session.
        previous?.router.history.destroy();
        const security = new BrowserSecurity(session, loseSession, options);
        const ready: Ready = {
          kind: 'ready',
          session,
          security,
          router: appRouter({
            session,
            security,
            parts: parts.router ?? {},
            refresh: (next) => refreshRef.current(next),
            logout: () => logoutRef.current(),
          }),
        };
        await navigate(ready.router, session, destination);
        request.signal.throwIfAborted();
        current.current = ready;
        setView(ready);
        preloadPages(() => security.snapshot().queries.isFetching() > 0);
      } catch (error) {
        if (request.signal.aborted) return;
        // A lost connection keeps the open application and its data; the session is checked again once Corfedo answers.
        if (
          current.current &&
          (error instanceof NetworkError || (error instanceof BrowserError && unreachableStatuses.includes(error.status)))
        )
          return;
        current.current?.security.dispose();
        current.current = undefined;
        if (error instanceof BrowserError && error.status === 401) {
          try {
            const signIn = await responseData(browserSignIn({ client: browserClient, signal: request.signal }));
            const automatic = parts.signIn?.automatic?.(signIn, returnedReason, currentPath());
            if (request.signal.aborted) return;
            if (automatic) window.location.assign(automatic);
            else setView({ kind: 'guest', signIn });
          } catch (failure) {
            if (!request.signal.aborted) setView({ kind: 'error', error: failure });
          }
        } else if (error instanceof BrowserError && error.status === 404) {
          // The base address of an installation that is not set up leads to setup.
          const setup = await responseData(browserSetupStatus({ client: browserClient, signal: request.signal })).catch(() => undefined);
          if (request.signal.aborted) return;
          if (setup && !setup.completed && setup.base) window.location.assign('/setup');
          else setView({ kind: 'finder' });
        } else setView({ kind: 'error', error });
      }
    },
    [loseSession, parts],
  );
  refreshRef.current = refresh;
  logoutRef.current = async () => {
    if (logoutBusy.current) return;
    logoutBusy.current = true;
    const previous = current.current;
    const token = previous?.session.antiforgeryToken;
    refreshRequest.current?.abort();
    previous?.security.dispose();
    current.current = undefined;
    setView({ kind: 'loading' });
    try {
      await responseData(browserLogout({ client: browserClient, headers: { 'X-Corfedo-CSRF': token ?? '' } }));
      channel.current?.postMessage('session-changed');
      await refresh();
    } catch (error) {
      setView({ kind: 'error', error });
    } finally {
      logoutBusy.current = false;
    }
  };
  useEffect(() => {
    void refresh();
    const focus = () => {
      if (document.visibilityState === 'visible' && !logoutBusy.current && connectivity.snapshot().state === 'online') void refresh();
    };
    let connected = connectivity.snapshot().state === 'online';
    const reconnected = connectivity.subscribe(() => {
      const online = connectivity.snapshot().state === 'online';
      if (online && !connected && !logoutBusy.current) void refresh();
      connected = online;
    });
    window.addEventListener('focus', focus);
    document.addEventListener('visibilitychange', focus);
    const timer = window.setInterval(focus, 60_000);
    const broadcast = new BroadcastChannel('corfedo-session');
    channel.current = broadcast;
    broadcast.onmessage = (event) => {
      if (event.data === 'session-changed') loseSession();
    };
    return () => {
      window.removeEventListener('focus', focus);
      document.removeEventListener('visibilitychange', focus);
      clearInterval(timer);
      reconnected();
      broadcast.close();
      refreshRequest.current?.abort();
      current.current?.security.dispose();
      current.current = undefined;
    };
  }, [refresh, loseSession]);
  if (view.kind === 'ready') return <RouterProvider key={view.security.instance} router={view.router} />;
  return (
    <main className={cn('grid min-h-dvh place-items-center bg-background px-4 py-10', view.kind === 'loading' && 'appear-late')}>
      <ConnectionBanner />
      <div className="w-full max-w-[25rem] rounded-xl border bg-card p-8 max-sm:p-6">
        <Brand className="mb-8 h-8 w-auto" />
        {view.kind === 'loading' ? (
          <Loading>Checking your session…</Loading>
        ) : view.kind === 'error' ? (
          <Failure error={view.error} retry={() => void refresh()} />
        ) : view.kind === 'finder' ? (
          <Finder />
        ) : view.kind === 'blocked' ? (
          <NetworkBlocked
            address={view.address}
            workspace={view.workspace}
            retry={() => loseSession()}
            signOut={() => void logoutRef.current()}
          />
        ) : (
          <>
            <h1 className="text-xl font-semibold">Sign in to {view.signIn.name}</h1>
            <p className="mt-2 text-muted-foreground">Continue with your organization’s sign-in.</p>
            {returnedReason && (
              <p role="alert" className="mt-4 text-danger">
                {parts.signIn?.failure ?? signInFailureMessages[returnedReason]}
              </p>
            )}
            <div className="mt-6 grid gap-2">
              {view.signIn.methods.map((method, index) => (
                <Button key={method.connectionId} asChild size="lg" variant={index === 0 ? 'default' : 'outline'}>
                  <a href={signInHref(method.connectionId, currentPath())}>Continue with {method.label}</a>
                </Button>
              ))}
            </div>
            {view.signIn.methods.length === 0 && (
              <Status busy={false}>No sign-in method is available for this workspace. Contact its administrator.</Status>
            )}
          </>
        )}
      </div>
    </main>
  );
}
/** The workspace's network allowlist does not include this browser's address. */
function NetworkBlocked({
  address,
  workspace,
  retry,
  signOut,
}: {
  address?: string;
  workspace?: string;
  retry: () => void;
  signOut: () => void;
}) {
  return (
    <>
      <h1 className="text-xl font-semibold">This network isn’t allowed for this workspace</h1>
      {address && (
        <p className="mt-2">
          Corfedo sees your address as <span className="font-mono text-code">{address}</span>.
        </p>
      )}
      <p className="mt-2 text-muted-foreground">
        Connect from an allowed network, or ask an administrator of {workspace ?? 'the workspace'} to allow this one.
      </p>
      <div className="mt-6 flex flex-wrap gap-2">
        <Button onClick={retry}>Try again</Button>
        <Button variant="outline" onClick={signOut}>
          Sign out
        </Button>
      </div>
    </>
  );
}

/** Opens a workspace by its address; a previous address leads to the workspace's current one. */
function Finder() {
  const [slug, setSlug] = useState(rememberedWorkspace);
  const [state, setState] = useState<{ kind: 'idle' | 'busy' | 'missing' } | { kind: 'error'; error: unknown }>({ kind: 'idle' });
  const find = async () => {
    const value = slug.trim().toLowerCase();
    if (!isTenantSlug(value)) {
      setState({ kind: 'missing' });
      return;
    }
    setState({ kind: 'busy' });
    try {
      const found = await responseData(browserFindWorkspace({ client: browserClient, query: { slug: value } }));
      rememberWorkspace(value);
      window.location.assign(found.origin);
    } catch (error) {
      setState(error instanceof BrowserError && error.status === 404 ? { kind: 'missing' } : { kind: 'error', error });
    }
  };
  return (
    <>
      <h1 className="text-xl font-semibold">Find your workspace</h1>
      <p className="mt-2 text-muted-foreground">Enter your workspace’s address.</p>
      <form
        className="mt-6 grid gap-4"
        onSubmit={(event) => {
          event.preventDefault();
          void find();
        }}
      >
        <div className="grid gap-2">
          <Label htmlFor="workspace-address">Workspace address</Label>
          <Input
            id="workspace-address"
            value={slug}
            onChange={(event) => {
              setSlug(event.target.value);
              setState({ kind: 'idle' });
            }}
            required
            maxLength={40}
            autoComplete="off"
            autoCapitalize="none"
            spellCheck={false}
            aria-invalid={state.kind === 'missing'}
            aria-describedby="workspace-hint"
          />
          <p id="workspace-hint" className="text-muted-foreground">
            {state.kind === 'missing' ? 'No workspace has this address.' : 'For example acme in acme.corfedo.app.'}
          </p>
        </div>
        <Button size="lg" disabled={state.kind === 'busy' || !slug.trim()}>
          {state.kind === 'busy' ? 'Finding…' : 'Continue'}
        </Button>
      </form>
      {state.kind === 'error' && <Failure error={state.error} />}
    </>
  );
}
// Moves the router to a path chosen from the refreshed session, such as a workspace just joined.
async function navigate(router: AppRouter, session: BrowserSession, destination?: Destination) {
  const href = destination?.(session);
  if (href) await router.navigate({ href, replace: true });
}
