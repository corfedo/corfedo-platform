import { MutationCache, QueryClient } from '@tanstack/react-query';
import type { BrowserSession, BrowserWorkspace } from '../api/generated';
import type { Client } from '../api/generated/client';
import { BrowserError, NetworkError, browserClient, retryable, revisionChanged } from '../api/http';
import type { MemberSearch } from '../routes/search';

/** The workspace's network allowlist refused the request; `address` is the address Corfedo sees. */
export type NetworkRefusal = { address?: string };
/** Called when the session no longer admits requests: without an argument it ended, with one the network was refused. */
export type SessionLost = (refused?: NetworkRefusal) => void;

/** Whether the scope's final write actions can be taken; a refusal carries the reason a page shows beside the disabled action. */
export type WritePolicy = { allowed: true } | { allowed: false; reason: string };
/** `client`: the API client the scope's reads and writes use (the Web API by default). */
export type ScopeOptions = { client?: Client; writes?: WritePolicy };
/** What a browser security context creates: the live scope's options, and an example scope beside each live workspace scope. */
export type SecurityOptions = { live?: ScopeOptions; example?: (session: BrowserSession, lost: SessionLost) => SecurityScope };

export class SecurityScope {
  // Reads retry twice after transient failures and wait while Corfedo cannot be reached. Writes are not retried and do not wait, so a
  // change is never sent later without the person. One whose outcome is unknown, or one refused because what it changes changed meanwhile,
  // reloads every read of the scope, so the page shows the current state.
  readonly queries = new QueryClient({
    defaultOptions: {
      queries: {
        retry: (failures, error) => failures < 2 && retryable(error),
        staleTime: 15_000,
        gcTime: 120_000,
        refetchOnWindowFocus: true,
      },
      mutations: { retry: false, networkMode: 'always' },
    },
    mutationCache: new MutationCache({
      onError: (error) => {
        if (((error instanceof NetworkError && error.unconfirmed) || revisionChanged(error)) && !this.signal.aborted)
          void this.queries.invalidateQueries({ queryKey: this.key });
      },
    }),
  });
  private readonly lifetime = new AbortController();
  readonly client: Client;
  readonly writes: WritePolicy;
  constructor(
    readonly session: BrowserSession,
    readonly tenant: BrowserWorkspace | undefined,
    private readonly lost: SessionLost,
    options: ScopeOptions = {},
  ) {
    this.client = options.client ?? browserClient;
    this.writes = options.writes ?? { allowed: true };
  }
  get tenantId() {
    return this.tenant?.tenantId;
  }
  get signal() {
    return this.lifetime.signal;
  }
  get headers() {
    return { 'X-Corfedo-CSRF': this.session.antiforgeryToken };
  }
  get key() {
    return ['protected', this.session.actorId, this.session.securityContext, this.tenantId ?? 'no-tenant'] as const;
  }
  assertCurrent() {
    this.signal.throwIfAborted();
  }
  async run<T>(operation: (signal: AbortSignal) => Promise<T>, signal?: AbortSignal): Promise<T> {
    this.assertCurrent();
    try {
      const result = await operation(signal ? AbortSignal.any([this.signal, signal]) : this.signal);
      this.assertCurrent();
      return result;
    } catch (error) {
      this.assertCurrent();
      // The session ended or the workspace no longer admits it: the page returns to sign-in. A refused network is shown as a page of its own,
      // because signing in again does not help.
      if (error instanceof BrowserError && error.status === 401) this.lost();
      else if (error instanceof BrowserError && error.code === 'network_not_allowed') this.lost({ address: error.address });
      throw error;
    }
  }
  dispose() {
    if (this.signal.aborted) return;
    this.lifetime.abort(new DOMException('The security context changed.', 'AbortError'));
    void this.queries.cancelQueries();
    this.queries.clear();
  }
}

export class BrowserSecurity {
  readonly instance = crypto.randomUUID();
  private current: SecurityScope;
  private exampleScope: SecurityScope | undefined;
  private readonly listeners = new Set<() => void>();
  constructor(
    private readonly session: BrowserSession,
    readonly lost: SessionLost,
    private readonly options: SecurityOptions = {},
  ) {
    this.current = new SecurityScope(session, undefined, lost, options.live);
  }
  snapshot = () => this.current;
  /** The example scope beside the selected workspace, which the Settings frame shows when there is one; it shares the live scope's lifetime. */
  get example() {
    return this.exampleScope;
  }
  subscribe = (listener: () => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };
  select(tenant?: BrowserWorkspace) {
    if (this.current.tenantId === tenant?.tenantId && !this.current.signal.aborted) return this.current;
    this.dispose();
    this.current = new SecurityScope(this.session, tenant, this.lost, this.options.live);
    this.exampleScope = tenant && this.options.example?.(this.session, this.lost);
    this.listeners.forEach((listener) => listener());
    return this.current;
  }
  dispose() {
    this.current.dispose();
    this.exampleScope?.dispose();
  }
}

export function currentPath() {
  const path = window.location.pathname + window.location.search + window.location.hash;
  return path.startsWith('/') && !path.startsWith('//') && !path.includes('\\') ? path : '/';
}

export const accessKeys = {
  overview: (scope: SecurityScope) => [...scope.key, 'overview'] as const,
  members: (scope: SecurityScope, search: MemberSearch) => [...scope.key, 'members', search] as const,
};
