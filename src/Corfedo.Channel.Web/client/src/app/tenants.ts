import type { BrowserSession, BrowserWorkspace } from '../api/generated';
import { currentPath } from './security';

/**
 * The membership in the workspace of this host, which the session was created for; undefined when the actor has none, or when it is suspended
 * or a directory withholds it.
 */
export function currentWorkspace(session: BrowserSession): BrowserWorkspace | undefined {
  return session.standing === 'Active' ? session.workspaces.find((item) => item.tenantId === session.tenantId) : undefined;
}

export function signInHref(connectionId: string, returnPath: string) {
  return `/web-api/login/${encodeURIComponent(connectionId)}?returnUrl=${encodeURIComponent(returnPath)}`;
}

export type SignInFailureReason = 'unavailable' | 'refused' | 'failed' | 'network' | 'groups';

export const signInFailureMessages: Record<SignInFailureReason, string> = {
  unavailable: 'That sign-in method is no longer available for this workspace. Choose another, or ask an administrator.',
  refused: 'Your identity provider did not complete the sign-in. Try again, or ask an administrator whether your account has access.',
  failed: 'Sign-in did not complete. Try again.',
  network: 'This network isn’t allowed for this workspace. Connect from an allowed network, or ask an administrator.',
  groups: 'Your identity provider did not send your groups. Try again, or ask an administrator.',
};

/**
 * The reason a failed sign-in returned with (the `signin` query parameter), and the path without it. An unknown reason reads as a failed
 * sign-in.
 */
export function signInFailure(path: string): { reason?: SignInFailureReason; path: string } {
  const url = new URL(path, 'https://workspace.invalid');
  const value = url.searchParams.get('signin');
  if (value === null) return { path };
  url.searchParams.delete('signin');
  const reason = value === 'unavailable' || value === 'refused' || value === 'network' || value === 'groups' ? value : 'failed';
  return { reason, path: url.pathname + url.search + url.hash };
}

let returned: { reason?: SignInFailureReason; path: string } | undefined;
let forgotten = false;

/**
 * The reason this page load returned with from a failed sign-in, read once and removed from the address so that a reload or the next
 * sign-in does not carry it back. After {@link forgetReturnedSignIn} it reports no reason.
 */
export function returnedSignIn(): { reason?: SignInFailureReason; path: string } {
  if (!returned) {
    returned = signInFailure(currentPath());
    if (returned.reason) window.history.replaceState(window.history.state, '', returned.path);
  }
  return forgotten ? { path: returned.path } : returned;
}

/** Ends showing the returned reason, so a page opened again later in this load does not repeat it. */
export function forgetReturnedSignIn() {
  forgotten = true;
}

/**
 * What an administrator reads when a test or recovery verification sign-in did not complete. The sentences are more diagnostic than the
 * member's, because the reader is configuring the connection.
 */
export function testSignInFailure(reason: SignInFailureReason, attempt: 'test' | 'verification') {
  const again = attempt === 'test' ? 'test again' : 'verify again';
  const messages: Record<SignInFailureReason, string> = {
    refused: `The identity provider returned an error. Check that your account is assigned to the application and that the client ID is correct, then ${again}.`,
    failed: `The sign-in did not complete. Check that the callback URL is registered exactly as shown, and that the issuer and client secret are correct, then ${again}.`,
    unavailable:
      attempt === 'test'
        ? 'The configuration changed while you were signing in. Test the current configuration.'
        : 'The configuration changed while you were signing in. Verify the sign-in again.',
    network: `This network isn’t allowed for this workspace. Connect from an allowed network, then ${again}.`,
    groups: `The groups claim could not be read. Check the groups claim of the connection and the provider’s groups settings, then ${again}.`,
  };
  return { title: `The ${attempt} sign-in did not complete`, message: messages[reason] };
}

const finderKey = 'corfedo.finder.slug';

/** The workspace address last opened from the finder in this browser; it only prefills the finder. */
export function rememberedWorkspace() {
  try {
    return window.localStorage.getItem(finderKey) ?? '';
  } catch {
    return '';
  }
}
export function rememberWorkspace(slug: string) {
  try {
    window.localStorage.setItem(finderKey, slug);
  } catch {
    /* Storage is optional. */
  }
}
