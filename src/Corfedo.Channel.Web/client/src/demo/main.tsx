import { registerAnalytics } from '../app/analytics';
import { start } from '../app/start';
import { registerWriteNote } from '../components/corfedo/WriteButton';
import { registerAiEntry } from '../features/conversations/composer/Composer';
import { SetupPage } from '../features/setup/SetupPage';
import { AiEntry } from './AiEntry';
import { demoAnalytics, recordArrival } from './analytics';
import { DisabledActionNote } from './DisabledActionNote';
import { demoParts } from './parts';
import { PrivacyNotice } from './PrivacyNotice';

// The entry point of the public demo build (`vite build --mode demo`). Its analytics, the note of a disabled action and the composer's AI
// entry are registered with hooks whose callers sit deep in product code. The privacy notice can be read without signing in.
recordArrival();
registerAnalytics(demoAnalytics);
registerWriteNote(DisabledActionNote);
registerAiEntry(AiEntry);
start(demoParts, { '/setup': SetupPage, '/privacy-notice': PrivacyNotice });
