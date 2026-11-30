/**
 * The public demo build's deployment settings, from the demo deployment; empty strings in other builds and for values the build was not
 * given. They end up in the public client, so they hold no secrets.
 */
declare const __CORFEDO_DEMO__: {
  /** The PostHog project key of the demo's analytics. */
  posthogKey: string;
  /** The label of the sign-in method that gives visitors Corfedo AI. */
  aiSignIn: string;
};
