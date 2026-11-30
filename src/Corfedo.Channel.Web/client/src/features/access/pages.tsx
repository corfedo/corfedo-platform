import { getRouteApi } from '@tanstack/react-router';
import { MemberPage } from './MemberPage';

// Route components of the member pages, loaded as one chunk.
const member = getRouteApi('/workspace/settings/members/$actorId');

export function MemberDetail() {
  const { actorId } = member.useParams();
  return <MemberPage key={actorId} actorId={actorId} />;
}
