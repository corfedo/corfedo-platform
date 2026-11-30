import { StrictMode, type ComponentType } from 'react';
import { createRoot } from 'react-dom/client';
import { App, type AppParts } from './App';
import { applyStoredTheme } from './theme';
import { connectivity, startConnectivity } from './connectivity';
import '../lib/csp';
import '@fontsource-variable/inter';
import '@fontsource-variable/jetbrains-mono';
import '../styles/app.css';

/** Pages an entry point serves outside the application, by path; they run without a browser session. */
export type StandalonePages = Record<string, ComponentType>;

/** Starts the web client: the application with what the entry point adds, or the entry point's page for this path. */
export function start(parts: AppParts, standalone: StandalonePages) {
  // A deployment replaced the hashed chunks this page references: reload once to load the current build. A failure shortly after
  // that reload is surfaced instead of reloading again. A failure while Corfedo cannot be reached is surfaced by the page that failed to
  // load, so the application does not reload into the browser's error page. The failure is not prevented: Vite would then resolve the
  // import without its module.
  const reloadKey = 'corfedo-preload-reload';
  window.addEventListener('vite:preloadError', () => {
    if (Date.now() - Number(sessionStorage.getItem(reloadKey) ?? 0) < 30_000) return;
    void connectivity.verify().then((reachable) => {
      if (!reachable) return;
      sessionStorage.setItem(reloadKey, String(Date.now()));
      window.location.reload();
    });
  });
  applyStoredTheme();
  startConnectivity();
  const Page = Object.hasOwn(standalone, window.location.pathname) ? standalone[window.location.pathname] : undefined;
  createRoot(document.getElementById('root')!).render(<StrictMode>{Page ? <Page /> : <App parts={parts} />}</StrictMode>);
}
