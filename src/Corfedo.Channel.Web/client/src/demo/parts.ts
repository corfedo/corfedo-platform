import type { AppParts } from '../app/App';
import { automaticSignIn, demoExamples, demoSignInFailure } from './demo';
import { DemoBanner } from './DemoBanner';
import { ExampleFrame, ExampleThread, ExampleThreads } from './example/frame';
import { DemoLanding, LandingIntro } from './LandingExamples';
import { exampleConversationPrefix, exampleRunPrefix } from './showcase/example';

/**
 * What the public demo build adds to the application: automatic sign-in, the banner,
 * search examples over its repositories, the landing's sentence about Corfedo, kept question and example conversations, and the example workspace, which Settings and the example conversations show. The example
 * workspace's module loads when the session starts.
 */
export const demoParts: AppParts = {
  security: async () => (await import('./example/scope')).demoSecurity,
  signIn: { automatic: automaticSignIn, failure: demoSignInFailure },
  router: {
    banner: DemoBanner,
    searchExamples: demoExamples,
    settings: (security) => security.example && { scope: security.example, Frame: ExampleFrame, heading: 'Example workspace' },
    thread: (security, threadId) =>
      security.example && threadId.startsWith(exampleConversationPrefix) ? { scope: security.example, Page: ExampleThread } : undefined,
    run: (security, runId) => (security.example && runId.startsWith(exampleRunPrefix) ? { scope: security.example } : undefined),
    sidebar: ExampleThreads,
    landing: DemoLanding,
    landingIntro: LandingIntro,
  },
};
