import { getRouteApi } from '@tanstack/react-router';
import {
  ConnectionActivity,
  ConnectionLayout,
  ConnectionOverview,
  ConnectionRepositories,
  ConnectionRules,
  ConnectionSettings,
} from './ConnectionPage';
import { RulePage } from './RulePage';
import { RepositoriesPage } from './RepositoriesPage';
import { SetupPage } from './SetupPage';
import { SourcePickerPage } from './SourcePickerPage';
import { SourcesPage } from './SourcesPage';

// Route components of the sources pages, loaded as one chunk.
const setup = getRouteApi('/workspace/settings/sources/new/$option');
const source = getRouteApi('/workspace/settings/sources/$connectionId');
const newRule = getRouteApi('/workspace/settings/sources/$connectionId/rules/new');
const rule = getRouteApi('/workspace/settings/sources/$connectionId/rules/$ruleId');

export const Sources = SourcesPage;
export const Repositories = RepositoriesPage;
export const NewSource = SourcePickerPage;
export function Setup() {
  const { option } = setup.useParams();
  return <SetupPage key={option} optionId={option} />;
}
export function Source() {
  const { connectionId } = source.useParams();
  return <ConnectionLayout key={connectionId} connectionId={connectionId} />;
}
export {
  ConnectionOverview as SourceOverview,
  ConnectionRepositories as SourceRepositories,
  ConnectionRules as SourceRules,
  ConnectionActivity as SourceActivity,
  ConnectionSettings as SourceSettings,
};
export function NewRule() {
  return <RulePage connectionId={newRule.useParams().connectionId} />;
}
export function Rule() {
  const { connectionId, ruleId } = rule.useParams();
  return <RulePage key={ruleId} connectionId={connectionId} ruleId={ruleId} />;
}
