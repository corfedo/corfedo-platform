import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const imported = vi.fn();
let optedOut = false;
const client = {
  init: vi.fn(),
  identify: vi.fn(),
  register: vi.fn(),
  capture: vi.fn(),
  reset: vi.fn(),
  has_opted_out_capturing: vi.fn(() => optedOut),
  opt_out_capturing: vi.fn(() => {
    optedOut = true;
  }),
  opt_in_capturing: vi.fn(() => {
    optedOut = false;
  }),
};
vi.mock('posthog-js', () => {
  imported();
  return { default: client };
});

/** A Storage over a Map, for local and session storage outside a browser. */
function storage(): Storage {
  const values = new Map<string, string>();
  return {
    get length() {
      return values.size;
    },
    clear: () => values.clear(),
    getItem: (key) => values.get(key) ?? null,
    key: (index) => [...values.keys()][index] ?? null,
    removeItem: (key) => {
      values.delete(key);
    },
    setItem: (key, value) => {
      values.set(key, String(value));
    },
  };
}

describe('demo analytics', () => {
  beforeEach(() => {
    vi.resetModules();
    imported.mockClear();
    optedOut = false;
    Object.values(client).forEach((mock) => mock.mockClear());
    const local = storage();
    vi.stubGlobal('localStorage', local);
    vi.stubGlobal('sessionStorage', storage());
    vi.stubGlobal('document', { cookie: '', referrer: 'https://news.example.test/item' });
    vi.stubGlobal('window', { location: { search: '?utm_source=hn&q=secret', host: 'demo.corfedo.ai' } });
    // Object.keys(localStorage) lists the stored names in a browser; the Map-backed stub lists them through a proxy.
    vi.stubGlobal(
      'localStorage',
      new Proxy(local, {
        ownKeys: () => Array.from({ length: local.length }, (_, i) => local.key(i)!),
        getOwnPropertyDescriptor: () => ({ enumerable: true, configurable: true }),
      }),
    );
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('keeps only the allowed search parameters of an address', async () => {
    const { recordedUrl } = await import('./analytics');
    expect(recordedUrl('https://demo.corfedo.ai/search?q=password&tab=code&page=2')).toBe('https://demo.corfedo.ai/search?tab=code');
    expect(recordedUrl('https://demo.corfedo.ai/security/findings?severity=Critical&q=x')).toBe(
      'https://demo.corfedo.ai/security/findings?severity=Critical',
    );
    expect(recordedUrl('https://demo.corfedo.ai/threads/1')).toBe('https://demo.corfedo.ai/threads/1');
  });

  it('removes search text from every address PostHog adds to an event', async () => {
    const { recordedEvent } = await import('./analytics');
    const event = recordedEvent({
      properties: {
        $current_url: 'https://demo.corfedo.ai/search?q=a',
        $session_entry_url: 'https://demo.corfedo.ai/search?q=b&tab=code',
        route: '/search',
      },
      $set: { $current_url: 'https://demo.corfedo.ai/search?q=c' },
      $set_once: { $initial_current_url: 'https://demo.corfedo.ai/?q=d', $initial_pathname: '/' },
    });
    expect(event).toEqual({
      properties: {
        $current_url: 'https://demo.corfedo.ai/search',
        $session_entry_url: 'https://demo.corfedo.ai/search?tab=code',
        route: '/search',
      },
      $set: { $current_url: 'https://demo.corfedo.ai/search' },
      $set_once: { $initial_current_url: 'https://demo.corfedo.ai/', $initial_pathname: '/' },
    });
  });

  it('records a referrer from the demo or its sign-in hosts as direct', async () => {
    const { recordedEvent } = await import('./analytics');
    const event = recordedEvent({
      properties: {
        $referrer: 'https://id.demo.corfedo.ai/',
        $referring_domain: 'id.demo.corfedo.ai',
        $session_entry_referrer: 'https://news.example.test/item',
      },
      $set_once: { $initial_referrer: 'https://demo.corfedo.ai/search', $initial_referring_domain: 'auth.demo.corfedo.ai' },
    });
    expect(event).toEqual({
      properties: { $referrer: '$direct', $referring_domain: '$direct', $session_entry_referrer: 'https://news.example.test/item' },
      $set_once: { $initial_referrer: '$direct', $initial_referring_domain: '$direct' },
    });
  });

  it('loads nothing and sends nothing before the visitor allows it', async () => {
    const { demoAnalytics, recordArrival, resume } = await import('./analytics');
    recordArrival();
    resume('visitor');
    demoAnalytics('search_submitted', { results: 3 });
    await Promise.resolve();
    expect(imported).not.toHaveBeenCalled();
    expect(client.capture).not.toHaveBeenCalled();
  });

  it('starts after Allow, sends the arrival with the first event only, and resumes on a later visit', async () => {
    const { allow, demoAnalytics, recordArrival } = await import('./analytics');
    recordArrival();
    allow('visitor');
    await vi.waitFor(() => expect(client.identify).toHaveBeenCalledWith('visitor'));
    expect(imported).toHaveBeenCalledTimes(1);
    expect(client.init.mock.calls[0]![1]).toMatchObject({ api_host: '/ingest', cross_subdomain_cookie: false, cookie_expiration: 183 });
    expect(client.register).toHaveBeenCalledWith({ $geoip_disable: true });
    demoAnalytics('search_submitted', { results: 3 });
    demoAnalytics('search_result_opened');
    await vi.waitFor(() => expect(client.capture).toHaveBeenCalledTimes(2));
    expect(client.capture.mock.calls[0]).toEqual([
      'search_submitted',
      { $referrer: 'https://news.example.test/item', utm_source: 'hn', results: 3 },
    ]);
    expect(client.capture.mock.calls[1]).toEqual(['search_result_opened', undefined]);

    vi.resetModules();
    const later = await import('./analytics');
    later.resume('visitor');
    await vi.waitFor(() => expect(client.identify).toHaveBeenCalledTimes(2));
  });

  it("stops after Don't allow and removes PostHog's storage", async () => {
    const { allow, decline, demoAnalytics } = await import('./analytics');
    allow('visitor');
    await vi.waitFor(() => expect(client.identify).toHaveBeenCalled());
    localStorage.setItem('ph_phc_test_posthog', '{}');
    decline();
    await vi.waitFor(() => expect(client.opt_out_capturing).toHaveBeenCalled());
    expect(client.reset).toHaveBeenCalled();
    expect(localStorage.getItem('ph_phc_test_posthog')).toBeNull();
    demoAnalytics('search_submitted');
    expect(client.capture).not.toHaveBeenCalled();

    // Allowing again on the same page opts the loaded client back in.
    allow('visitor');
    await vi.waitFor(() => expect(client.opt_in_capturing).toHaveBeenCalledWith({ captureEventName: false }));
    demoAnalytics('search_submitted');
    await vi.waitFor(() => expect(client.capture).toHaveBeenCalledTimes(1));
  });

  it("removes PostHog's storage when the visitor declines on a page where analytics never started", async () => {
    const { decline } = await import('./analytics');
    localStorage.setItem('ph_phc_test_posthog', '{}');
    decline();
    expect(localStorage.getItem('ph_phc_test_posthog')).toBeNull();
    expect(imported).not.toHaveBeenCalled();
  });

  it("removes PostHog's storage once the choice has expired", async () => {
    const { resume } = await import('./analytics');
    localStorage.setItem('corfedo-demo-analytics', JSON.stringify({ consent: 'allowed', at: Date.now() - 184 * 24 * 60 * 60 * 1000 }));
    localStorage.setItem('ph_phc_test_posthog', '{}');
    resume('visitor');
    expect(localStorage.getItem('ph_phc_test_posthog')).toBeNull();
    expect(imported).not.toHaveBeenCalled();
  });

  it('asks for the choice after a search or the wait, and not again once the visitor has chosen', async () => {
    vi.useFakeTimers();
    try {
      const { decline, demoAnalytics, whenCardIsDue } = await import('./analytics');
      const ask = vi.fn();
      const stop = whenCardIsDue(ask, 20_000);
      vi.advanceTimersByTime(19_999);
      expect(ask).not.toHaveBeenCalled();
      demoAnalytics('search_submitted', {});
      expect(ask).toHaveBeenCalledTimes(1);
      decline();
      demoAnalytics('search_submitted', {});
      vi.advanceTimersByTime(20_000);
      expect(ask).toHaveBeenCalledTimes(1);
      stop();

      localStorage.clear();
      const waited = vi.fn();
      whenCardIsDue(waited, 20_000);
      vi.advanceTimersByTime(20_000);
      expect(waited).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it('sends a sign-in host as the arrival referrer as direct', async () => {
    vi.stubGlobal('document', { cookie: '', referrer: 'https://id.demo.corfedo.ai/' });
    const { allow, demoAnalytics, recordArrival } = await import('./analytics');
    recordArrival();
    allow('visitor');
    demoAnalytics('search_submitted', { results: 1 });
    await vi.waitFor(() => expect(client.capture).toHaveBeenCalled());
    expect(client.capture.mock.calls[0]).toEqual(['search_submitted', { $referrer: '$direct', utm_source: 'hn', results: 1 }]);
  });
});

describe('consent', () => {
  beforeEach(() => {
    vi.stubGlobal('localStorage', storage());
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('is asked again after six months', async () => {
    const { storeConsent, storedConsent } = await import('./consent');
    const day = 24 * 60 * 60 * 1000;
    storeConsent('declined', 0);
    expect(storedConsent(182 * day)).toBe('declined');
    expect(storedConsent(184 * day)).toBeUndefined();
  });

  it('ignores a malformed choice', async () => {
    const { storedConsent } = await import('./consent');
    localStorage.setItem('corfedo-demo-analytics', '{"consent":"maybe","at":1}');
    expect(storedConsent()).toBeUndefined();
    localStorage.setItem('corfedo-demo-analytics', 'not json');
    expect(storedConsent()).toBeUndefined();
  });
});
