import { getRouteApi } from '@tanstack/react-router';
import { AdministrationLayout } from './AdministrationLayout';

// Route components of the repository details page under Settings, loaded as one chunk with the shared tabs it reuses.
const details = getRouteApi('/workspace/settings/repositories/$repositoryId');

export function RepositoryDetails() {
  const { repositoryId } = details.useParams();
  return <AdministrationLayout key={repositoryId} repositoryId={repositoryId} />;
}
export { AdministrationOverview as RepositoryDetailsOverview } from './AdministrationOverview';
export { ProcessingPage as RepositoryDetailsProcessing } from '../repository/ProcessingPage';
export { AccessPage as RepositoryDetailsAccess } from '../repository/AccessPage';
export { SettingsPage as RepositoryDetailsSettings } from '../repository/SettingsPage';
