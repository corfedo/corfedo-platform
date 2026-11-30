import { describe, expect, it } from 'vitest';
import { settingsGroups } from './sections';

const labels = (permissions: string[]) =>
  settingsGroups(permissions).map((group) => [group.label, group.sections.map((section) => section.label)]);

describe('settings sections', () => {
  it('shows only the sections the actor may manage and leaves out empty groups', () => {
    expect(labels(['SourcesRead', 'SourcesWrite'])).toEqual([['Code', ['Sources', 'Repositories']]]);
    expect(labels(['MembersRead', 'SignInRead', 'ClientApplicationsRead'])).toEqual([
      ['Workspace', ['Members', 'Sign-in']],
      ['Governance', ['Client access', 'Network access']],
    ]);
    expect(labels(['SearchHistoryRead', 'ConversationsRead'])).toEqual([]);
  });

  it('shows Integrations, after AI, to integration readers', () => {
    expect(labels(['IntegrationsRead'])).toEqual([['Integrations', ['Integrations']]]);
    expect(labels(['AiManage', 'IntegrationsRead', 'AuditRead']).map(([group]) => group)).toEqual(['AI', 'Integrations', 'Governance']);
  });

  it('shows Contexts, after Repositories, to workspace context managers', () => {
    expect(labels(['WorkspaceContextsWrite'])).toEqual([['Code', ['Contexts']]]);
    expect(labels(['SourcesRead', 'WorkspaceContextsWrite'])).toEqual([['Code', ['Sources', 'Repositories', 'Contexts']]]);
  });

  it('shows the audit log to audit readers', () => {
    expect(labels(['AuditRead'])).toEqual([['Governance', ['Audit log']]]);
  });

  it('shows AI traces, before Privacy, only while every run has Structure', () => {
    expect(labels(['AgentTracesRead', 'SettingsWrite'])).toEqual([
      ['Workspace', ['General']],
      ['Governance', ['Privacy']],
    ]);
    expect(settingsGroups(['AgentTracesRead', 'SettingsWrite'], true)[1].sections.map((section) => section.label)).toEqual([
      'AI traces',
      'Privacy',
    ]);
    expect(settingsGroups(['SettingsWrite'], true)[1].sections.map((section) => section.label)).toEqual(['Privacy']);
  });
});
