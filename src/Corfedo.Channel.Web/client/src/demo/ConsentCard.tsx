import { useEffect, useRef, useState } from 'react';
import { useRouteContext, useRouterState } from '@tanstack/react-router';
import { capture } from '../app/analytics';
import { allow, decline, onSearch, resume } from './analytics';
import { storedConsent } from './consent';
import { Button } from '@/components/ui/button';

/** Without a search, the card asks after this long on the page. */
const askAfterMs = 20_000;
/** Clicks on the card are ignored this long after it appears, so a click meant for the page cannot become a choice. */
const armAfterMs = 600;

const openers = new Set<() => void>();
/** Shows the card again, for "Privacy choices". */
export function openPrivacyChoices() {
  openers.forEach((open) => open());
}

/**
 * The public demo's analytics: the consent card and the events derived from
 * navigation. The card asks after the first completed search or 20 seconds, at the bottom left of the page, over the sidebar and the
 * search filters rather than the results list, with two equal choices and no close button, and stays until one is made.
 */
export function DemoAnalytics() {
  const { session } = useRouteContext({ from: '__root__' });
  const [open, setOpen] = useState(false);
  useEffect(() => {
    resume(session.actorId);
  }, [session.actorId]);
  useEffect(() => {
    if (storedConsent()) return;
    const ask = () => setOpen(true);
    const timer = window.setTimeout(ask, askAfterMs);
    const stop = onSearch(ask);
    return () => {
      window.clearTimeout(timer);
      stop();
    };
  }, []);
  useEffect(() => {
    const show = () => setOpen(true);
    openers.add(show);
    return () => {
      openers.delete(show);
    };
  }, []);
  const route = useNavigationEvents();
  return (
    open && (
      <ConsentCard
        choose={(consent) => {
          if (consent === 'allowed') {
            allow(session.actorId);
            // The page the visitor is on counts as viewed once recording starts.
            if (route) capture('$pageview', { route });
          } else decline();
          setOpen(false);
        }}
      />
    )
  );
}

function ConsentCard({ choose }: { choose: (consent: 'allowed' | 'declined') => void }) {
  const [armed, setArmed] = useState(false);
  useEffect(() => {
    const timer = window.setTimeout(() => setArmed(true), armAfterMs);
    return () => window.clearTimeout(timer);
  }, []);
  const pick = (consent: 'allowed' | 'declined') => {
    if (armed) choose(consent);
  };
  return (
    <section
      data-corfedo-demo
      aria-labelledby="consent-title"
      className="fixed left-4 bottom-4 z-50 grid w-[min(24rem,calc(100vw-2rem))] gap-3 rounded-xl border bg-background p-4 text-sm shadow-lg"
    >
      <h2 id="consent-title" className="text-base font-semibold">
        Help us improve Corfedo
      </h2>
      <p>
        Can we record how you use this demo: your search terms and the pages and code you open? It shows our small team what to fix. No ads,
        no selling, no screen recording. Stored in the EU with PostHog. You can change this anytime in Privacy choices.
      </p>
      <div className="flex items-center gap-2">
        <Button className="flex-1" onClick={() => pick('allowed')}>
          Allow
        </Button>
        <Button variant="outline" className="flex-1 text-foreground" onClick={() => pick('declined')}>
          Don’t allow
        </Button>
      </div>
      <a href="/privacy-notice" target="_blank" rel="noopener" className="justify-self-start font-medium link">
        Details
      </a>
    </section>
  );
}

/** Page views with the route template, and the demo's events that follow from navigation and from typing into a Settings form. */
function useNavigationEvents() {
  const route = useRouterState({ select: (state) => state.matches.at(-1)?.fullPath });
  const href = useRouterState({ select: (state) => state.location.href });
  useEffect(() => {
    if (!route) return;
    capture('$pageview', { route });
    if (route.startsWith('/settings')) capture('showcase_page_viewed', { route });
    if (route.includes('/code/')) capture('code_opened', { route });
  }, [route, href]);
  const started = useRef<string>(undefined);
  useEffect(() => {
    const input = (event: Event) => {
      const form = event.target instanceof Element && event.target.closest('form');
      if (!form || !route?.startsWith('/settings') || started.current === href) return;
      started.current = href;
      capture('form_started', { route });
    };
    document.addEventListener('input', input, true);
    return () => document.removeEventListener('input', input, true);
  }, [route, href]);
  return route;
}
