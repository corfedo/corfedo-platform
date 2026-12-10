import type { BrowserSignIn, BrowserSignInMethod } from '../api/generated';
import type { SearchExample } from '../features/search/Landing';
import { signInHref, type SignInFailureReason } from '../app/tenants';

/** Content of the public demo build (`vite build --mode demo`), which only its entry point reaches. */

export const demoLinks = {
  about: 'https://corfedo.ai',
  contact: 'https://corfedo.ai/contact',
  docs: 'https://docs.corfedo.ai',
  selfHosting: 'https://docs.corfedo.ai/operate/single-host/',
};

/**
 * Where a browser without a session goes: the login of the preferred connection, which the sign-in methods list first. A page load
 * that returned from a failed sign-in stays on the sign-in page, so a failing provider cannot cause a redirect loop.
 */
export function automaticSignIn(signIn: BrowserSignIn, returned: SignInFailureReason | undefined, path: string): string | undefined {
  const preferred = signIn.methods[0];
  return preferred && !returned ? signInHref(preferred.connectionId, path) : undefined;
}

/**
 * What the composer offers a visitor without an AI profile: a sign-in with the demo's AI sign-in method (the method labelled `label`), or that
 * method when the session already used it; nothing when the workspace has no such method.
 */
export function aiSignIn(
  methods: BrowserSignInMethod[],
  sessionConnectionId: string,
  label: string,
): { offered: BrowserSignInMethod } | { signedIn: BrowserSignInMethod } | undefined {
  const method = label ? methods.find((x) => x.label === label) : undefined;
  if (!method) return undefined;
  return method.connectionId === sessionConnectionId ? { signedIn: method } : { offered: method };
}

export const demoSignInFailure = 'The demo could not start your visit. Try again in a few minutes.';

/** Examples over the demo's repositories. */
export const demoExamples: SearchExample[] = [
  { title: 'Find request routing', query: 'route repo:axum -file:tests' },
  { title: 'Find a definition', query: 'sym:Runtime kind:struct repo:tokio' },
  { title: 'Search repositories that use a package', query: 'spawn_blocking depends_on:cargo/hyper' },
];
