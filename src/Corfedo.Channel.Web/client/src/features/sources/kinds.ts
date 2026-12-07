import type { BrowserForgeCredential, BrowserForgeCredentialKind, BrowserForgeProvider } from '../../api/generated';

/** A write-only credential value the form collects; `secret` fields are password inputs, `multiline` fields are text areas. */
export type CredentialField = { name: string; label: string; hint?: string; secret?: boolean; multiline?: boolean; placeholder?: string };

/**
 * Where a connection of the kind points. `saas`: the provider's cloud service only. `optional`: the cloud service unless the
 * checkbox asks for a self-hosted server. `required`: the server URL is always entered.
 */
export type OriginMode =
  | { mode: 'saas'; cloud: string }
  | { mode: 'optional'; cloud: string; selfHosted: string; placeholder: string }
  | { mode: 'required'; placeholder: string };

export type KindInfo = {
  kind: BrowserForgeCredentialKind;
  label: string;
  /** Providers the kind serves; each setup option picks one. */
  providers: readonly BrowserForgeProvider[];
  /** The token scopes or app permissions the kind needs, as one sentence. */
  access: string;
  fields: readonly CredentialField[];
  owner: { placeholder: string; hint: string };
  origin: OriginMode;
  icon: 'app' | 'token';
};

const token: CredentialField = { name: 'token', label: 'Token', secret: true };

/** Credential kinds with their fields and origins. Each has an adapter in every installation. */
export const kinds: readonly KindInfo[] = [
  {
    kind: 'GitHubApp',
    label: 'GitHub App',
    icon: 'app',
    providers: ['GitHub'],
    access: 'Repository permissions Contents and Metadata, read-only.',
    fields: [
      { name: 'appId', label: 'App ID', placeholder: '123456' },
      { name: 'installationId', label: 'Installation ID', placeholder: '12345678' },
      {
        name: 'privateKeyPem',
        label: 'Private key',
        multiline: true,
        secret: true,
        hint: 'The contents of the .pem file GitHub generated for the app.',
        placeholder: '-----BEGIN RSA PRIVATE KEY-----',
      },
    ],
    owner: { placeholder: 'acme', hint: 'An organization or user.' },
    origin: {
      mode: 'optional',
      cloud: 'https://github.com',
      selfHosted: 'GitHub Enterprise Server',
      placeholder: 'https://github.example.com',
    },
  },
  {
    kind: 'GitHubToken',
    label: 'GitHub token',
    icon: 'token',
    providers: ['GitHub'],
    access: 'Fine-grained: Contents and Metadata, read-only. Classic: the repo scope.',
    fields: [token],
    owner: { placeholder: 'acme', hint: 'An organization or user.' },
    origin: {
      mode: 'optional',
      cloud: 'https://github.com',
      selfHosted: 'GitHub Enterprise Server',
      placeholder: 'https://github.example.com',
    },
  },
  {
    kind: 'GitLabToken',
    label: 'GitLab token',
    icon: 'token',
    providers: ['GitLab'],
    access: 'The read_api and read_repository scopes, or api.',
    fields: [token],
    owner: { placeholder: 'acme/platform', hint: 'A group, a subgroup path or a user.' },
    origin: { mode: 'optional', cloud: 'https://gitlab.com', selfHosted: 'GitLab self-managed', placeholder: 'https://gitlab.example.com' },
  },
  {
    kind: 'GiteaToken',
    label: 'Gitea or Forgejo token',
    icon: 'token',
    providers: ['Gitea', 'Forgejo'],
    access: 'The read:repository and read:user scopes, and read:organization for organization repositories.',
    fields: [{ name: 'username', label: 'Account name', hint: 'The account the token belongs to. Git signs in with it.' }, token],
    owner: { placeholder: 'acme', hint: 'An organization or user.' },
    origin: { mode: 'required', placeholder: 'https://git.example.com' },
  },
  {
    kind: 'BitbucketCloudToken',
    label: 'Bitbucket Cloud token',
    icon: 'token',
    providers: ['BitbucketCloud'],
    access: 'Repositories, read-only.',
    fields: [
      {
        name: 'workspace',
        label: 'Workspace',
        placeholder: 'acme',
        hint: 'The workspace slug. Rules without an owner list this workspace.',
      },
      token,
    ],
    owner: { placeholder: 'acme', hint: 'A workspace.' },
    origin: { mode: 'saas', cloud: 'https://bitbucket.org' },
  },
  {
    kind: 'AzureDevOpsToken',
    label: 'Azure DevOps token',
    icon: 'token',
    providers: ['AzureDevOps'],
    access: 'Code (Read), scoped to the organization.',
    fields: [{ name: 'organization', label: 'Organization', placeholder: 'acme' }, token],
    owner: { placeholder: 'acme/Platform', hint: 'The organization, or organization/project.' },
    origin: { mode: 'saas', cloud: 'https://dev.azure.com' },
  },
  {
    kind: 'GerritToken',
    label: 'Gerrit token',
    icon: 'token',
    providers: ['Gerrit'],
    access: 'Read access to the projects you want to search.',
    fields: [{ name: 'username', label: 'Username', hint: 'The Gerrit username the token belongs to.' }, token],
    owner: { placeholder: 'platform', hint: 'A path such as platform, which includes platform/build.' },
    origin: { mode: 'required', placeholder: 'https://gerrit.example.com' },
  },
];

export function kindInfo(kind: BrowserForgeCredentialKind) {
  return kinds.find((item) => item.kind === kind)!;
}

export const providerLabels: Record<BrowserForgeProvider, string> = {
  GitHub: 'GitHub',
  GitLab: 'GitLab',
  BitbucketCloud: 'Bitbucket Cloud',
  Gitea: 'Gitea',
  Forgejo: 'Forgejo',
  AzureDevOps: 'Azure DevOps',
  GenericGit: 'Git',
  Gerrit: 'Gerrit',
};

/** The host of an origin as shown to people: `https://github.com` reads `github.com`. */
export function host(origin: string) {
  try {
    return new URL(origin).host;
  } catch {
    return origin;
  }
}

export const originMessages = {
  missing: 'Enter the server address.',
  form: "Enter the server's https address without a path, for example https://git.example.com.",
  host: "IP addresses and localhost are not accepted. Use the server's DNS name.",
};
/**
 * A server URL as entered, trimmed, or a message for an obvious mistake: not https, a path, query or user name, an IP address
 * or localhost. The server checks and canonicalizes the origin.
 */
export function originInput(text: string): { origin: string; error?: undefined } | { origin?: undefined; error: string } {
  const value = text.trim();
  if (!value) return { error: originMessages.missing };
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return { error: originMessages.form };
  }
  if (url.protocol !== 'https:' || url.pathname !== '/' || /[?#@]/.test(value) || /^https:\/\/[^/]+\/./i.test(value))
    return { error: originMessages.form };
  // URL parsing turns numeric hosts such as 2130706433 or 0x7f.1 into dotted IPv4 addresses.
  const hostname = url.hostname.toLowerCase();
  if (
    hostname.startsWith('[') ||
    /^\d+(\.\d+){3}$/.test(hostname) ||
    hostname === 'localhost' ||
    hostname.endsWith('.localhost') ||
    hostname.endsWith('.')
  )
    return { error: originMessages.host };
  return { origin: value };
}

/** The credential object for the kind: exactly one member is set, with the values trimmed except for secrets. */
export function credential(kind: BrowserForgeCredentialKind, values: Record<string, string>): BrowserForgeCredential {
  const value = (name: string) =>
    kindInfo(kind).fields.find((field) => field.name === name)?.secret ? (values[name] ?? '') : (values[name] ?? '').trim();
  switch (kind) {
    case 'GitHubApp':
      return { gitHubApp: { appId: value('appId'), installationId: value('installationId'), privateKeyPem: value('privateKeyPem') } };
    case 'GitHubToken':
      return { gitHubToken: { token: value('token').trim() } };
    case 'GitLabToken':
      return { gitLabToken: { token: value('token').trim() } };
    case 'GiteaToken':
      return { giteaToken: { username: value('username'), token: value('token').trim() } };
    case 'BitbucketCloudToken':
      return { bitbucketCloudToken: { workspace: value('workspace'), token: value('token').trim() } };
    case 'AzureDevOpsToken':
      return { azureDevOpsToken: { organization: value('organization'), token: value('token').trim() } };
    case 'GerritToken':
      return { gerritToken: { username: value('username'), token: value('token').trim() } };
  }
}

/** The first missing field of the kind, for the form's required-field message. */
export function missingField(kind: BrowserForgeCredentialKind, values: Record<string, string>) {
  return kindInfo(kind).fields.find((field) => !(values[field.name] ?? '').trim());
}
