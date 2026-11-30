/** The visitor's answer to the analytics card, kept in local storage (strictly necessary) for six months, then asked again. */
export type Consent = 'allowed' | 'declined';

const key = 'corfedo-demo-analytics';
/** How long a choice lasts; PostHog's cookie lasts as long. */
export const consentDays = 183;
const lifetime = consentDays * 24 * 60 * 60 * 1000;

export function storedConsent(now = Date.now()): Consent | undefined {
  try {
    const stored = JSON.parse(localStorage.getItem(key) ?? 'null') as { consent?: unknown; at?: unknown } | null;
    if (!stored || (stored.consent !== 'allowed' && stored.consent !== 'declined') || typeof stored.at !== 'number') return undefined;
    return now - stored.at < lifetime ? stored.consent : undefined;
  } catch {
    return undefined;
  }
}

export function storeConsent(consent: Consent, now = Date.now()) {
  localStorage.setItem(key, JSON.stringify({ consent, at: now }));
}
