import type { PostHog } from 'posthog-js';
import type { AnalyticsSink } from '../app/analytics';
import { consentDays, storeConsent, storedConsent } from './consent';

/**
 * Product analytics of the public demo build. Nothing is loaded, stored or sent before the
 * visitor allows it: `posthog-js` is imported only then, events before it are dropped, and the referrer and UTM parameters of the first page
 * load are kept in memory and sent with the first event after it. Declining removes PostHog's storage.
 */

const searchParameters = ['tab', 'view', 'kind', 'severity', 'status', 'ecosystem'];

/** The URL with only the allowed search parameters, so search text and other values in the address are not recorded with events. */
export function recordedUrl(value: string) {
  const url = new URL(value);
  const params = new URLSearchParams([...url.searchParams].filter(([name]) => searchParameters.includes(name)));
  return `${url.origin}${url.pathname}${params.size ? `?${params}` : ''}`;
}

/**
 * Whether a host is the demo's own or one of its sign-in hosts (subdomains of the demo's host). Automatic sign-in on a first visit returns
 * from the sign-in host, so such a referrer names no source; UTM parameters, which the sign-in keeps in the address, name campaigns.
 */
function ownHost(host: string) {
  return host === window.location.host || host.endsWith(`.${window.location.host}`);
}

/**
 * Applies `recordedUrl` to every address PostHog adds to an event, its person properties and its set-once properties: the properties whose
 * names end in `url`, such as `$current_url`, `$session_entry_url` and `$initial_current_url`. Referrers from the demo's own hosts
 * (`$referrer`, `$referring_domain` and their initial and session-entry forms) become `$direct`.
 */
export function recordedEvent<T extends { properties?: object; $set?: object; $set_once?: object } | null>(event: T): T {
  for (const properties of [event?.properties, event?.$set, event?.$set_once] as (Record<string, unknown> | undefined)[])
    for (const [name, value] of Object.entries(properties ?? {})) {
      if (typeof value !== 'string') continue;
      if (name.endsWith('url') && URL.canParse(value)) properties![name] = recordedUrl(value);
      else if (name.endsWith('referrer') && URL.canParse(value) && ownHost(new URL(value).host)) properties![name] = '$direct';
      else if (name.endsWith('referring_domain') && ownHost(value)) properties![name] = '$direct';
    }
  return event;
}

/** The referrer and UTM parameters of the page load that started the visit. */
let arrival: Record<string, string> = {};
/** Keeps the referrer and UTM parameters of this page load, before the application changes the address. */
export function recordArrival() {
  const params = new URLSearchParams(window.location.search);
  const referrer = URL.canParse(document.referrer) && !ownHost(new URL(document.referrer).host) ? document.referrer : '$direct';
  arrival = Object.fromEntries([
    ['$referrer', referrer],
    ...[...params].filter(([name]) => name.startsWith('utm_')).map(([name, value]) => [name, value.slice(0, 200)]),
  ]);
}
let arrivalSent = false;
let posthog: Promise<PostHog> | undefined;
const searchListeners = new Set<() => void>();

function start(actorId: string) {
  posthog ??= import('posthog-js').then(({ default: client }) => {
    client.init(__CORFEDO_DEMO__.posthogKey, {
      api_host: '/ingest',
      ui_host: 'https://eu.posthog.com',
      person_profiles: 'identified_only',
      autocapture: false,
      capture_pageview: false,
      capture_pageleave: false,
      rageclick: false,
      capture_dead_clicks: false,
      capture_exceptions: false,
      capture_performance: false,
      capture_heatmaps: false,
      enable_heatmaps: false,
      disable_session_recording: true,
      disable_surveys: true,
      disable_product_tours: true,
      disable_conversations: true,
      disable_web_experiments: true,
      advanced_disable_feature_flags: true,
      disable_external_dependency_loading: true,
      save_referrer: false,
      // The cookie stays on the demo's host, so other sites of the domain do not receive it and declining can remove it, and it lasts as
      // long as the visitor's choice.
      cross_subdomain_cookie: false,
      cookie_expiration: consentDays,
      before_send: recordedEvent,
    });
    // A visitor who declined earlier on this page load opted the loaded client out, and init does not run again.
    if (client.has_opted_out_capturing()) client.opt_in_capturing({ captureEventName: false });
    // PostHog sees the edge's address, not the visitor's, so it derives no location from it.
    client.register({ $geoip_disable: true });
    client.identify(actorId);
    return client;
  });
  return posthog;
}

/**
 * Starts analytics for a visitor who allowed it earlier, once the session's actor is known. Without a current choice (none yet, or one
 * older than six months) it removes PostHog's local storage and cookie, so they do not outlive the choice.
 */
export function resume(actorId: string) {
  const consent = storedConsent();
  if (!consent) removeStorage();
  if (__CORFEDO_DEMO__.posthogKey && consent === 'allowed') void start(actorId);
}

export function allow(actorId: string) {
  storeConsent('allowed');
  if (__CORFEDO_DEMO__.posthogKey) void start(actorId);
}

/** Records the refusal, stops capturing and removes PostHog's local storage and cookies, which an earlier "Allow" may have left. */
export function decline() {
  storeConsent('declined');
  const loaded = posthog;
  posthog = undefined;
  if (loaded)
    void loaded.then((client) => {
      client.opt_out_capturing();
      client.reset();
      removeStorage();
    });
  else removeStorage();
}

function removeStorage() {
  for (const name of Object.keys(localStorage)) if (name.startsWith('ph_') || name.startsWith('__ph')) localStorage.removeItem(name);
  for (const name of Object.keys(sessionStorage)) if (name.startsWith('ph_') || name.startsWith('__ph')) sessionStorage.removeItem(name);
  for (const cookie of document.cookie.split('; ')) {
    const name = cookie.split('=')[0]!;
    if (name.startsWith('ph_')) document.cookie = `${name}=; Max-Age=0; Path=/`;
  }
}

/**
 * Calls `ask` when the analytics card is due: after a completed search or after `afterMs` on the page, while the visitor has made no
 * choice. Returns the function that stops it.
 */
export function whenCardIsDue(ask: () => void, afterMs: number) {
  const due = () => {
    if (!storedConsent()) ask();
  };
  const timer = setTimeout(due, afterMs);
  searchListeners.add(due);
  return () => {
    clearTimeout(timer);
    searchListeners.delete(due);
  };
}

export const demoAnalytics: AnalyticsSink = (event, properties) => {
  if (event === 'search_submitted') searchListeners.forEach((listener) => listener());
  if (!posthog || storedConsent() !== 'allowed') return;
  const first = !arrivalSent;
  arrivalSent = true;
  void posthog.then((client) => client.capture(event, first ? { ...arrival, ...properties } : properties));
};
