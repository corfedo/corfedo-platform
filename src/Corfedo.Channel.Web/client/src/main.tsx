import { start } from './app/start';
import { SetupPage } from './features/setup/SetupPage';

// Installation setup and recovery run without a browser session, outside the application.
start({}, { '/setup': SetupPage });
