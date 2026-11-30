import { getRouteApi } from '@tanstack/react-router';
import { NewServiceAccountPage, ServiceAccountPage, ServiceAccountsPage } from './ServiceAccountPages';

// Route components of the service account pages, loaded as one chunk.
const account = getRouteApi('/workspace/settings/service-accounts/$actorId');
const list = getRouteApi('/workspace/settings/service-accounts');

export function ServiceAccounts() {
  return <ServiceAccountsPage search={list.useSearch()} />;
}
export const NewServiceAccount = NewServiceAccountPage;
export function ServiceAccountDetail() {
  const { actorId } = account.useParams();
  return <ServiceAccountPage key={actorId} actorId={actorId} />;
}
