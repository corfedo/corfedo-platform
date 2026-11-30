import { getRouteApi } from '@tanstack/react-router';
import { signInOptions } from '../setup/templates';
import { ConnectionPage } from './ConnectionPage';
import { SignInPickerPage, SignInSetupPage } from './NewConnectionPage';
import { SignInPage } from './SignInPage';

// Route components of the sign-in pages, loaded as one chunk.
const setup = getRouteApi('/workspace/settings/sign-in/new/$template');
const connection = getRouteApi('/workspace/settings/sign-in/$connectionId');
const provisioning = getRouteApi('/workspace/settings/sign-in/$connectionId/provisioning');

export const SignIn = SignInPage;
export const NewSignIn = SignInPickerPage;
export function SetupSignIn() {
  const { template } = setup.useParams();
  return <SignInSetupPage key={template} option={signInOptions.find((option) => option.slug === template)!} />;
}
export function SignInConnection() {
  const { connectionId } = connection.useParams();
  return <ConnectionPage key={connectionId} connectionId={connectionId} />;
}
export function SignInProvisioning() {
  const { connectionId } = provisioning.useParams();
  return <ConnectionPage key={connectionId} connectionId={connectionId} view="provisioning" />;
}
