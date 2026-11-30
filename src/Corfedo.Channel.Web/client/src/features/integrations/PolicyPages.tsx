import { PageTitle } from '../../components/Primitives';
import { CallbackLayout } from './parts';

/** `/privacy`: the page the Teams app package links to as its privacy policy. */
export function PrivacyPolicyPage() {
  return (
    <CallbackLayout>
      <PageTitle title="Privacy">
        Your organization runs this Corfedo workspace. Its privacy policy covers what you share with Corfedo, also in Microsoft Teams and
        Slack.
      </PageTitle>
      <p>Ask your administrator for your organization&rsquo;s privacy policy.</p>
    </CallbackLayout>
  );
}

/** `/terms`: the page the Teams app package links to as its terms of use. */
export function TermsOfUsePage() {
  return (
    <CallbackLayout>
      <PageTitle title="Terms of use">
        Your organization runs this Corfedo workspace. Its terms of use apply when you use Corfedo, also in Microsoft Teams and Slack.
      </PageTitle>
      <p>Ask your administrator for your organization&rsquo;s terms of use.</p>
    </CallbackLayout>
  );
}
