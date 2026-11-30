import { demoLinks } from './demo';
import { DemoAnalytics, openPrivacyChoices } from './ConsentCard';

/** States that the workspace is the public demo, with links to Corfedo, to contact and to the analytics choice, and runs its analytics. */
export function DemoBanner() {
  return (
    <div data-corfedo-demo className="flex shrink-0 flex-wrap items-center gap-x-3 gap-y-1 border-b bg-muted px-4 py-2 text-sm">
      <p className="min-w-0 flex-1 basis-64">You are exploring the public Corfedo demo with open-source repositories.</p>
      <a href={demoLinks.about} className="font-medium link">
        About Corfedo
      </a>
      <a href={demoLinks.contact} className="font-medium link">
        Contact us
      </a>
      <button type="button" onClick={openPrivacyChoices} className="font-medium link">
        Privacy choices
      </button>
      <DemoAnalytics />
    </div>
  );
}
