import { getRouteApi } from '@tanstack/react-router';
import { AddGroupMembersPage, AddGroupRepositoriesPage } from './AddPages';
import { GroupPage } from './GroupPage';
import { GroupsPage } from './GroupsPage';

// Route components of the group pages, loaded as one chunk.
const groups = getRouteApi('/workspace/settings/groups');
const group = getRouteApi('/workspace/settings/groups/$groupId');
const addMembers = getRouteApi('/workspace/settings/groups/$groupId/members/add');
const addRepositories = getRouteApi('/workspace/settings/groups/$groupId/repositories/add');

export function Groups() {
  return <GroupsPage search={groups.useSearch()} />;
}
export function GroupDetail() {
  const { groupId } = group.useParams();
  return <GroupPage key={groupId} groupId={groupId} />;
}
export function AddMembers() {
  const { groupId } = addMembers.useParams();
  return <AddGroupMembersPage key={groupId} groupId={groupId} />;
}
export function AddRepositories() {
  const { groupId } = addRepositories.useParams();
  return <AddGroupRepositoriesPage key={groupId} groupId={groupId} />;
}
