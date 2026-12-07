import type { BrowserForgeCredentialKind, BrowserForgeProvider } from '../../api/generated';
import type { MarkName } from '../../components/corfedo/brand/marks';
import { kindInfo } from './kinds';

/**
 * One way to add a connection: a forge with one credential kind. Options are the tiles of the picker and the setup pages under
 * `/settings/sources/new/:option`; `mark` is the forge's logo.
 */
export type SourceOption = {
  id: string;
  title: string;
  line: string;
  kind: BrowserForgeCredentialKind;
  provider: BrowserForgeProvider;
  mark: MarkName;
};

/** Setup options in the order the picker shows them. */
export const sourceOptions = [
  {
    id: 'github-app',
    title: 'GitHub App',
    kind: 'GitHubApp',
    provider: 'GitHub',
    mark: 'github',
    line: 'Installed on an organization or account, with short-lived tokens.',
  },
  {
    id: 'github-token',
    title: 'GitHub token',
    kind: 'GitHubToken',
    provider: 'GitHub',
    mark: 'github',
    line: 'A fine-grained or classic personal access token.',
  },
  {
    id: 'gitlab',
    title: 'GitLab',
    kind: 'GitLabToken',
    provider: 'GitLab',
    mark: 'gitlab',
    line: 'A personal, group or project access token.',
  },
  { id: 'gitea', title: 'Gitea', kind: 'GiteaToken', provider: 'Gitea', mark: 'gitea', line: 'An access token on your Gitea server.' },
  {
    id: 'forgejo',
    title: 'Forgejo',
    kind: 'GiteaToken',
    provider: 'Forgejo',
    mark: 'forgejo',
    line: 'An access token on a Forgejo server such as Codeberg.',
  },
  {
    id: 'bitbucket-cloud',
    title: 'Bitbucket Cloud',
    kind: 'BitbucketCloudToken',
    provider: 'BitbucketCloud',
    mark: 'bitbucket',
    line: 'An access token or a scoped API token.',
  },
  {
    id: 'azure-devops',
    title: 'Azure DevOps',
    kind: 'AzureDevOpsToken',
    provider: 'AzureDevOps',
    mark: 'azure-devops',
    line: 'A personal access token scoped to one organization.',
  },
  {
    id: 'gerrit',
    title: 'Gerrit',
    kind: 'GerritToken',
    provider: 'Gerrit',
    mark: 'gerrit',
    line: 'An access token on your Gerrit server.',
  },
] as const satisfies readonly SourceOption[];

export type SetupOption = (typeof sourceOptions)[number];
export type SourceOptionId = SetupOption['id'];
export const optionIds: readonly SourceOptionId[] = sourceOptions.map((item) => item.id);
export function option(id: SourceOptionId): SetupOption {
  return sourceOptions.find((item) => item.id === id)!;
}

export type InstructionLink = { href: string; label: string };
/** One numbered instruction. `link` opens the forge page it names; `missing` says which value the link waits for. */
export type InstructionStep = { title: string; text: string; link?: InstructionLink; missing?: string };

/**
 * What the instructions depend on: the server URL as validated by `originInput` when one is entered, the Corfedo web origin,
 * the workspace slug and the credential fields typed so far.
 */
export type InstructionValues = { origin?: string; web: string; slug: string; fields: Record<string, string> };

const query = (values: Record<string, string>) => new URLSearchParams(values).toString();
const segment = /^[A-Za-z0-9._-]+$/;

/**
 * The forge origin the links use: the entered server once it is valid, the cloud service before that, and none for servers that
 * are always entered until their URL is valid.
 */
export function linkOrigin(option: SourceOption, entered?: string) {
  if (entered) return entered.replace(/\/+$/, '');
  const mode = kindInfo(option.kind).origin;
  return mode.mode === 'required' ? undefined : mode.cloud;
}

/** The setup instructions of an option with links resolved against the values entered so far. */
export function instructions(option: SetupOption, values: InstructionValues): InstructionStep[] {
  const origin = linkOrigin(option, values.origin);
  const at = (path: string, label: string, parameters?: Record<string, string>): InstructionLink | undefined =>
    origin === undefined ? undefined : { href: `${origin}${path}${parameters ? `?${query(parameters)}` : ''}`, label };
  const field = (name: string) => {
    const value = (values.fields[name] ?? '').trim();
    return segment.test(value) ? value : undefined;
  };
  const serverFirst = origin === undefined ? 'Enter the server URL to get links to its settings pages.' : undefined;
  switch (option.id) {
    case 'github-app':
      return [
        {
          title: 'Register the app',
          link: at('/settings/apps/new', 'Register a GitHub App', {
            name: `Corfedo ${values.slug}`,
            url: values.web,
            public: 'false',
            webhook_active: 'false',
            contents: 'read',
          }),
          text:
            'The link fills in the name, the homepage, read-only Contents (Metadata is added automatically) and turns webhooks off. Live sync is not ' +
            "supported. The name must be unique on the forge. For an app owned by an organization, open the organization's Settings › Developer settings › " +
            'GitHub Apps › New GitHub App and enter the same values. Then select Create GitHub App.',
        },
        { title: 'Copy the App ID', text: "The App ID is on the app's General page, under About." },
        {
          title: 'Generate a private key',
          text: 'Under Private keys, select Generate a private key, then paste the contents of the downloaded .pem file below.',
        },
        {
          title: 'Install the app',
          text:
            'Select Install App, then choose the account or organization and the repositories. The installation ID is the number ' +
            "at the end of the installation page's URL (…/settings/installations/12345678).",
        },
      ];
    case 'github-token': {
      // github.com documents pre-filled fine-grained tokens; GitHub Enterprise Server does not, so its link has no parameters.
      const cloud = origin === 'https://github.com';
      return [
        {
          title: 'Create a fine-grained token (recommended)',
          link: at(
            '/settings/personal-access-tokens/new',
            'New fine-grained token',
            cloud ? { name: 'Corfedo', description: `Corfedo ${values.slug}`, contents: 'read' } : undefined,
          ),
          text:
            (cloud ? 'The link fills in the name and read-only Contents. ' : 'Name the token Corfedo and give it read-only Contents. ') +
            'Metadata read is added automatically. Set Resource owner to the organization and choose the repositories. An organization may require an ' +
            'owner to approve the token before it works.',
        },
        {
          title: 'Or create a classic token',
          link: at('/settings/tokens/new', 'New classic token'),
          text: 'Enter a note such as Corfedo and select the repo scope.',
        },
        { title: 'Choose an expiry', text: 'The connection page warns 14 days before the token expires.' },
      ];
    }
    case 'gitlab':
      return [
        {
          title: 'Create a personal access token',
          link: at('/-/user_settings/personal_access_tokens', 'New personal access token', {
            name: 'Corfedo',
            scopes: 'read_api,read_repository',
          }),
          text: 'The link fills in the name and the read_api and read_repository scopes. If GitLab asks for a token type, choose Legacy token.',
        },
        {
          title: 'Or use a group or project token',
          text:
            "Where available, open the group's or project's Settings › Access tokens and add a token with the " +
            'Reporter role and the same scopes.',
        },
      ];
    case 'gitea':
    case 'forgejo':
      return [
        {
          title: 'Generate a token',
          link: at('/user/settings/applications', 'Applications settings'),
          missing: serverFirst,
          text: 'Under Generate new token, name the token Corfedo and set Repository and organization access to All (public, private, and limited).',
        },
        {
          title: 'Select permissions',
          text: 'Set repository and user to Read, and organization to Read for organization repositories. Then generate the token.',
        },
        { title: 'Enter the account name', text: 'The account name is the username the token belongs to.' },
      ];
    case 'bitbucket-cloud': {
      const workspace = field('workspace');
      return [
        {
          title: 'Create a workspace access token',
          missing: workspace ? undefined : 'Enter the workspace below to get a link to its access token settings.',
          link: workspace
            ? { href: `https://bitbucket.org/${workspace}/workspace/settings/access-tokens`, label: 'Workspace access tokens' }
            : undefined,
          text:
            'Select Create access token and give it Repositories Read. Workspace access tokens need a Premium plan. Repository and project access ' +
            'tokens are created in their own settings with the same permission.',
        },
        {
          title: 'Or create an API token with scopes',
          link: { href: 'https://id.atlassian.com/manage-profile/security/api-tokens', label: 'Atlassian API tokens' },
          text: 'Select Create API token with scopes, choose Bitbucket as the app and select the read:repository:bitbucket scope.',
        },
      ];
    }
    case 'azure-devops': {
      const organization = field('organization');
      return [
        {
          title: 'Create a personal access token',
          missing: organization ? undefined : 'Enter the organization below to get a link to its token settings.',
          link: organization
            ? { href: `https://dev.azure.com/${organization}/_usersSettings/tokens`, label: 'Personal access tokens' }
            : undefined,
          text: 'Select New Token.',
        },
        {
          title: 'Scope it to the organization',
          text:
            'Choose this organization only. Tokens for all accessible organizations are not supported. Under ' +
            'Scopes, select Code, Read.',
        },
      ];
    }
    case 'gerrit':
      return [
        {
          title: 'Sign in as the account Corfedo uses',
          text: 'Use an account that can read every project you want to search. The token you generate next belongs to it.',
        },
        {
          title: 'Generate a token',
          link: at('/settings/#HTTPCredentials', 'HTTP credentials'),
          missing: serverFirst,
          text:
            'Under HTTP Credentials, enter a token ID such as Corfedo and select Generate. If HTTP Credentials has no token ID field, ' +
            'generate an HTTP password there instead. Corfedo does not warn before a token ends, so if you set a lifetime, use ' +
            'Replace credential on the connection page before then.',
        },
        { title: 'Enter the username', text: 'The username is under Settings › Profile.' },
      ];
  }
}
