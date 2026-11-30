import {
  ActivityIcon,
  BlocksIcon,
  BookIcon,
  BoxesIcon,
  BotIcon,
  CpuIcon,
  ScrollTextIcon,
  CableIcon,
  EyeOffIcon,
  GaugeIcon,
  KeySquareIcon,
  LogInIcon,
  NetworkIcon,
  ServerIcon,
  SlidersHorizontalIcon,
  UsersIcon,
  UsersRoundIcon,
  type LucideIcon,
} from 'lucide-react';

/**
 * A settings section: its sidebar label, path and the permission that lets the actor manage it. A section that needs every run's
 * Structure is shown only while the workspace shows every run to the actor. `terms` are the words of its settings that also find it in
 * the command palette.
 */
export type SettingsSection = { label: string; to: SettingsPath; icon: LucideIcon; permission: string; everyRun?: true; terms: string };
export type SettingsPath =
  | '/settings/workspace'
  | '/settings/members'
  | '/settings/groups'
  | '/settings/service-accounts'
  | '/settings/sign-in'
  | '/settings/sources'
  | '/settings/repositories'
  | '/settings/contexts'
  | '/settings/ai/providers'
  | '/settings/ai/profiles'
  | '/settings/ai/limits'
  | '/settings/integrations'
  | '/settings/client-access'
  | '/settings/network-access'
  | '/settings/audit'
  | '/settings/traces'
  | '/settings/privacy';
export type SettingsGroup = { label: string; sections: SettingsSection[] };

const groups: SettingsGroup[] = [
  {
    label: 'Workspace',
    sections: [
      {
        label: 'General',
        to: '/settings/workspace',
        icon: SlidersHorizontalIcon,
        permission: 'SettingsWrite',
        terms: 'workspace name description slug url default repository role tenant id',
      },
      {
        label: 'Members',
        to: '/settings/members',
        icon: UsersIcon,
        permission: 'MembersRead',
        terms: 'people users invite role administrator suspend',
      },
      { label: 'Groups', to: '/settings/groups', icon: UsersRoundIcon, permission: 'GroupsRead', terms: 'teams permissions' },
      {
        label: 'Service accounts',
        to: '/settings/service-accounts',
        icon: CpuIcon,
        permission: 'ServiceAccountsRead',
        terms: 'bots automation api keys',
      },
      {
        label: 'Sign-in',
        to: '/settings/sign-in',
        icon: LogInIcon,
        permission: 'SignInRead',
        terms: 'sso oidc login identity provider entra okta google',
      },
    ],
  },
  {
    label: 'Code',
    sections: [
      {
        label: 'Sources',
        to: '/settings/sources',
        icon: CableIcon,
        permission: 'SourcesRead',
        terms: 'forge github gitlab connections credentials discovery',
      },
      { label: 'Repositories', to: '/settings/repositories', icon: BookIcon, permission: 'SourcesRead', terms: 'indexing builds reindex' },
      { label: 'Contexts', to: '/settings/contexts', icon: BoxesIcon, permission: 'WorkspaceContextsWrite', terms: 'saved contexts scope' },
    ],
  },
  {
    label: 'AI',
    sections: [
      {
        label: 'Providers',
        to: '/settings/ai/providers',
        icon: ServerIcon,
        permission: 'AiManage',
        terms: 'models llm openai anthropic claude bedrock azure foundry gemini vertex',
      },
      { label: 'Profiles', to: '/settings/ai/profiles', icon: BotIcon, permission: 'AiManage', terms: 'agent model default profile' },
      { label: 'Spending limits', to: '/settings/ai/limits', icon: GaugeIcon, permission: 'AiManage', terms: 'budget cost spend' },
    ],
  },
  {
    label: 'Integrations',
    sections: [
      {
        label: 'Integrations',
        to: '/settings/integrations',
        icon: BlocksIcon,
        permission: 'IntegrationsRead',
        terms: 'slack microsoft teams chat bot app install',
      },
    ],
  },
  {
    label: 'Governance',
    sections: [
      {
        label: 'Client access',
        to: '/settings/client-access',
        icon: KeySquareIcon,
        permission: 'ClientApplicationsRead',
        terms: 'mcp sdk api cli coding agents personal api keys key lifetimes',
      },
      {
        label: 'Network access',
        to: '/settings/network-access',
        icon: NetworkIcon,
        permission: 'ClientApplicationsRead',
        terms: 'ip addresses allowlist cidr',
      },
      { label: 'Audit log', to: '/settings/audit', icon: ScrollTextIcon, permission: 'AuditRead', terms: 'events history' },
      {
        label: 'AI traces',
        to: '/settings/traces',
        icon: ActivityIcon,
        permission: 'AgentTracesRead',
        everyRun: true,
        terms: 'runs agent runs',
      },
      {
        label: 'Privacy',
        to: '/settings/privacy',
        icon: EyeOffIcon,
        permission: 'SettingsWrite',
        terms: 'credential masking access events network addresses usage',
      },
    ],
  },
];

/**
 * The groups with the sections the actor may manage; a group without such a section is left out. `everyRun`: every run of the workspace
 * has Structure for the actor.
 */
export function settingsGroups(permissions: readonly string[], everyRun = false): SettingsGroup[] {
  return groups
    .map((group) => ({
      ...group,
      sections: group.sections.filter((section) => permissions.includes(section.permission) && (!section.everyRun || everyRun)),
    }))
    .filter((group) => group.sections.length > 0);
}
