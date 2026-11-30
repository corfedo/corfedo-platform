import { useEffect, useState } from 'react';
import { PageTitle } from '../components/Primitives';
import { decline } from './analytics';
import { storeConsent, storedConsent, type Consent } from './consent';
import { Button } from '@/components/ui/button';

/**
 * The public demo's privacy notice for its analytics and GitHub sign-in, a page outside the application that
 * can be read without signing in. The choice made here applies when the demo next loads.
 */
export function PrivacyNotice() {
  useEffect(() => {
    document.title = 'Privacy notice · Corfedo demo';
  }, []);
  const section = 'grid gap-2';
  const heading = 'text-base font-semibold';
  return (
    <div data-corfedo-demo className="mx-auto grid w-full max-w-3xl gap-6 px-6 py-8 text-sm leading-6 max-sm:px-4">
      <PageTitle title="Privacy notice">How the public Corfedo demo records its use, and your choices.</PageTitle>
      <section className={section}>
        <h2 className={heading}>Who is responsible</h2>
        <p>
          Wojciech Wentland runs this demo and decides how its data is used. Write to{' '}
          <a href="mailto:privacy@corfedo.ai" className="font-medium link">
            privacy@corfedo.ai
          </a>{' '}
          with any question or request.
        </p>
      </section>
      <section className={section}>
        <h2 className={heading}>What we record when you allow it</h2>
        <ul className="list-disc space-y-1 pl-5">
          <li>The searches you run, including their text, the number of results and how long they took.</li>
          <li>The pages you open, the results and code you open, and clicks on actions that are turned off in the demo.</li>
          <li>The page that sent you here, when your browser shares it, and campaign tags in the first address you opened.</li>
        </ul>
        <p>
          These are linked to a random ID that the demo gives your browser. PostHog does not receive your name or email. We do not record
          your screen, anything you type into forms other than search text, or other clicks. Nothing is recorded unless you choose Allow.
        </p>
      </section>
      <section className={section}>
        <h2 className={heading}>Why</h2>
        <p>
          To see which parts of Corfedo people use and where they get stuck, so we can improve it. The legal basis is your consent. We do
          not show ads or sell data. Allowing it is optional, and the demo works the same if you don’t.
        </p>
      </section>
      <section className={section}>
        <h2 className={heading}>Who processes it</h2>
        <p>
          PostHog processes the recorded data for us under a data processing agreement. Our PostHog project is hosted in the EU. PostHog is
          a US company, and some processing may take place outside the EEA under the EU-US Data Privacy Framework and the EU standard
          contractual clauses.
        </p>
        <p>Corfedo AI sends your questions and the code it reads to Anthropic, which runs the Claude models that answer them.</p>
        <p>
          Every request to the demo goes through Cloudflare, which protects it from attacks and abuse. Cloudflare sees your network address
          and the pages you request. Cloudflare is a US company, and some processing may take place outside the EEA under the EU-US Data
          Privacy Framework and the EU standard contractual clauses.
        </p>
      </section>
      <section className={section}>
        <h2 className={heading}>If you sign in with GitHub</h2>
        <p>
          Signing in with GitHub is optional. It lets you ask Corfedo AI questions and use Corfedo from your own tools. GitHub gives us your
          GitHub user ID, username, name and email address. If your email is not public on GitHub, we ask for one. We keep these, with the
          questions you ask Corfedo AI and its answers, to provide what you signed in for (GDPR Article 6(1)(b)). We keep them until your
          account is deleted. Write to{' '}
          <a href="mailto:privacy@corfedo.ai" className="font-medium text-primary hover:underline">
            privacy@corfedo.ai
          </a>{' '}
          to have it deleted.
        </p>
      </section>
      <section className={section}>
        <h2 className={heading}>What is stored in your browser</h2>
        <p>
          Your choice is kept in local storage for six months. After you allow it, PostHog keeps a random ID in local storage and in a
          cookie whose name starts with <code>ph_</code>, for as long as your choice lasts.
        </p>
      </section>
      <section className={section}>
        <h2 className={heading}>How long we keep it</h2>
        <p>Recorded use is kept for 12 months.</p>
        <p>
          Our server logs hold network addresses and the pages requested. Corfedo’s activity log also records the network address and
          browser of each sign-in and action. Both are kept for 30 days on our own server in Poland to keep the demo secure and protect it
          from abuse. They are needed to run the demo, so they are kept whatever you choose, on the basis of our legitimate interest (GDPR
          Article 6(1)(f)).
        </p>
      </section>
      <section className={section}>
        <h2 className={heading}>Your choices and rights</h2>
        <p>
          You can change your choice anytime, here or with Privacy choices in the demo’s banner. Don’t allow stops recording and removes
          PostHog’s data from your browser. It does not delete what was recorded before. Write to us to have that deleted.
        </p>
        <p>
          You can withdraw your consent, ask for a copy of your data, its correction or deletion, ask us to restrict its use, object to
          processing based on our legitimate interest, and receive the data you gave with your consent in a portable form. You can also
          complain to a data protection authority.
        </p>
        <Choice />
      </section>
    </div>
  );
}

const choiceLabels: Record<Consent, string> = { allowed: 'You allowed recording.', declined: 'You did not allow recording.' };

/** The visitor's current choice, with both choices. */
function Choice() {
  const [consent, setConsent] = useState(() => storedConsent());
  const choose = (next: Consent) => {
    if (next === 'allowed') storeConsent(next);
    else decline();
    setConsent(next);
  };
  return (
    <div className="flex flex-wrap items-center gap-2">
      <p role="status" className="mr-2">
        {consent ? choiceLabels[consent] : 'You have not chosen yet.'}
      </p>
      <Button
        size="sm"
        variant={consent === 'allowed' ? 'default' : 'outline'}
        aria-pressed={consent === 'allowed'}
        onClick={() => choose('allowed')}
      >
        Allow
      </Button>
      <Button
        size="sm"
        variant={consent === 'declined' ? 'default' : 'outline'}
        aria-pressed={consent === 'declined'}
        onClick={() => choose('declined')}
      >
        Don’t allow
      </Button>
    </div>
  );
}
