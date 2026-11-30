import { createClient } from './generated/client';
import { connectivity, unreachableStatuses } from '../app/connectivity';

export const browserClient = createClient({ baseUrl: '', credentials: 'same-origin', cache: 'no-store' });
/** A refused or failed request; `correlationId` is the server's `X-Correlation-ID`, quoted to support to find the request. */
export class BrowserError extends Error {
  /** `address`: with `network_not_allowed`, the address Corfedo sees. */
  constructor(
    public readonly status: number,
    public readonly code: string,
    message: string,
    public readonly correlationId?: string,
    public readonly address?: string,
  ) {
    super(message);
  }
}

/** The object changed after the page read it: the expected revision the change carried is no longer current. */
export const revisionChanged = (error: unknown): error is BrowserError =>
  error instanceof BrowserError && error.code === 'revision_changed';

/** Another object already has the name or identifier the change gave; the message says which. */
export const alreadyExists = (error: unknown): error is BrowserError => error instanceof BrowserError && error.code === 'already_exists';

/** A failed save of a form with a name: a name another object has shows at the name field (`name`), any other failure below the fields. */
export function nameFailure(error: unknown): { name?: string; other?: unknown } {
  return alreadyExists(error) ? { name: error.message } : { other: error ?? undefined };
}

export function correlationOf(response: Response) {
  return response.headers.get('X-Correlation-ID') ?? undefined;
}
/**
 * No response arrived. A read can be repeated; a write sent without a response is `unconfirmed`: the change may or may not have been made,
 * so the page reloads its data instead of assuming either.
 */
export class NetworkError extends Error {
  constructor(public readonly unconfirmed: boolean) {
    super(
      unconfirmed
        ? 'The connection was lost after the change was sent. The page reloads its data to show the current state.'
        : 'Cannot reach Corfedo. Check your connection and try again.',
    );
  }
}

const reads = new Set(['GET', 'HEAD']);

/** Reads that failed without a response or at an unavailable gateway are retried; refusals and conflicts are not. */
export function retryable(error: unknown) {
  return error instanceof NetworkError ? !error.unconfirmed : error instanceof BrowserError && [502, 503, 504].includes(error.status);
}

export async function responseData<T>(pending: Promise<{ data?: T; error?: unknown; request?: Request; response?: Response }>): Promise<T> {
  const result = await pending;
  if (!result.response) {
    if (result.error instanceof DOMException && result.error.name === 'AbortError') throw result.error;
    connectivity.suspect();
    throw new NetworkError(result.request !== undefined && !reads.has(result.request.method));
  }
  if (unreachableStatuses.includes(result.response.status)) connectivity.suspect();
  else connectivity.answered();
  if (!result.response.ok) {
    const failure = result.error as { error?: string; message?: string; address?: string | null } | undefined;
    throw new BrowserError(
      result.response.status,
      failure?.error ?? 'request_failed',
      failure?.message ?? 'The request could not be completed. Please try again.',
      correlationOf(result.response),
      failure?.address ?? undefined,
    );
  }
  return result.data as T;
}
