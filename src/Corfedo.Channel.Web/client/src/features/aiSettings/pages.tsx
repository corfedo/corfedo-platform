import { getRouteApi } from '@tanstack/react-router';
import { ProviderPickerPage, ProviderSetupPage } from './AddProviderPages';
import { LimitsPage } from './LimitsPage';
import { providerOptions } from './model';
import { ProfileEditorPage } from './ProfileEditorPage';
import { ProfilesPage } from './ProfilesPage';
import { ProviderPage } from './ProviderPage';
import { ProvidersPage } from './ProvidersPage';

// Route components of the AI settings pages, loaded as one chunk.
const setup = getRouteApi('/workspace/settings/ai/providers/new/$kind');
const provider = getRouteApi('/workspace/settings/ai/providers/$providerId');
const profile = getRouteApi('/workspace/settings/ai/profiles/$profileId');

export const Providers = ProvidersPage;
export const NewProvider = ProviderPickerPage;
export function SetupProvider() {
  const { kind } = setup.useParams();
  return <ProviderSetupPage key={kind} option={providerOptions.find((option) => option.slug === kind)!} />;
}
export function ProviderDetail() {
  const { providerId } = provider.useParams();
  return <ProviderPage key={providerId} providerId={providerId} />;
}
export const Profiles = ProfilesPage;
export function NewProfile() {
  return <ProfileEditorPage />;
}
export function ProfileDetail() {
  const { profileId } = profile.useParams();
  return <ProfileEditorPage key={profileId} profileId={profileId} />;
}
export const Limits = LimitsPage;
