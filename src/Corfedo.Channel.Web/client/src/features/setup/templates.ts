import type {
  BrowserBundledProvider,
  BrowserGroupsAbsence,
  BrowserSignInCondition,
  BrowserSignInConfiguration,
  BrowserSignInTemplate,
  BrowserSubjectMapping,
} from '../../api/generated';
import type { MarkName } from '../../components/corfedo/brand/marks';

/** The editable fields of a sign-in connection on the setup page; the client secret is never read back. */
export type ConnectionDraft = {
  name: string;
  template: BrowserSignInTemplate;
  issuer: string;
  clientId: string;
  clientSecret: string;
  subjectMapping: BrowserSubjectMapping;
  emailClaim: string;
  displayNameClaim: string;
  /** The claim listing the person's groups; empty reads no groups. */
  groupsClaim: string;
  groupsClaimAbsent: BrowserGroupsAbsence;
  conditions: BrowserSignInCondition[];
  /** Only people who meet every condition may join; otherwise anyone the provider authenticates may. */
  restricted: boolean;
  scopes: string[];
};

type Template = {
  label: string;
  /** The issuer every tenant of the provider shares, filled and kept read-only; otherwise a placeholder shows its shape. */
  issuer?: string;
  issuerPlaceholder: string;
  subjectMapping: BrowserSubjectMapping;
  emailClaim: string;
  displayNameClaim: string;
  /** Admission conditions the template starts with, for the installer to complete. */
  conditions: BrowserSignInCondition[];
  hint: string;
  /** Where the callback URL is registered at the provider. */
  registration: string;
  /** What the provider sends in the groups claim and how to make it send it; claims groups list these values. */
  groups: string;
};

/**
 * One tile of Settings › Sign-in › Add connection and its setup page at `/settings/sign-in/new/<slug>`: the tile's muted line, the
 * sentence under the setup page's title, what to do in step 1 and the provider's console when it has one address for everyone.
 */
export type SignInOption = {
  slug: string;
  template: BrowserSignInTemplate;
  line: string;
  summary: string;
  register: string;
  console?: { href: string; label: string };
  issuerHint?: string;
};

export const signInOptions: SignInOption[] = [
  {
    slug: 'entra-id',
    template: 'EntraId',
    line: 'Work accounts of your organization',
    summary: 'Members sign in with their work account.',
    register: 'Register a web application and create a client secret for it. You add the redirect URI after saving.',
    console: {
      href: 'https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade',
      label: 'Open App registrations in Entra',
    },
    issuerHint: 'Contains the Directory (tenant) ID from the application’s Overview.',
  },
  {
    slug: 'okta',
    template: 'Okta',
    line: 'Accounts of your Okta organization',
    summary: 'Members sign in with their Okta account.',
    register: 'In the Okta Admin Console, create an OIDC web application under Applications. You add the redirect URI after saving.',
    issuerHint: 'Your Okta organization or authorization server URL.',
  },
  {
    slug: 'google-workspace',
    template: 'GoogleWorkspace',
    line: 'Google accounts',
    summary: 'Members sign in with their Google Workspace account.',
    register: 'Create an OAuth client of type web application. You add the redirect URI after saving.',
    console: { href: 'https://console.cloud.google.com/apis/credentials', label: 'Open Credentials in Google Cloud' },
  },
  {
    slug: 'authentik',
    template: 'Authentik',
    line: 'Accounts of your Authentik instance',
    summary: 'Members sign in with their Authentik account.',
    register: 'In Authentik, create an OAuth2/OpenID provider and an application for it. You add the redirect URI after saving.',
    issuerHint: 'The OpenID Configuration Issuer from the provider’s overview, ending in /application/o/{application slug}/.',
  },
  {
    slug: 'oidc',
    template: 'Generic',
    line: 'Keycloak, Auth0 and others',
    summary: 'Members sign in through your OpenID Connect provider.',
    register: 'Create a confidential client for web sign-in at your provider. You add the redirect URI after saving.',
    issuerHint: 'The issuer from the provider’s discovery document (/.well-known/openid-configuration).',
  },
];

/** The logo of each identity provider; the bundled account service has none. */
export const signInMarks: Partial<Record<BrowserSignInTemplate, MarkName>> = {
  EntraId: 'microsoft',
  Okta: 'okta',
  GoogleWorkspace: 'google',
  Authentik: 'authentik',
  Generic: 'openid',
};

export const signInOptionSlugs = signInOptions.map((option) => option.slug);

const identityKeyNames: Record<BrowserSubjectMapping, string> = { Subject: 'subject', EntraObjectId: 'object ID' };

/** The claim mapping in one line: "identity from object ID, email from email, name from name, groups from groups". */
export function mappingSummary(draft: Pick<ConnectionDraft, 'subjectMapping' | 'emailClaim' | 'displayNameClaim' | 'groupsClaim'>) {
  return [
    `identity from ${identityKeyNames[draft.subjectMapping]}`,
    draft.emailClaim && `email from ${draft.emailClaim}`,
    draft.displayNameClaim && `name from ${draft.displayNameClaim}`,
    draft.groupsClaim && `groups from ${draft.groupsClaim}`,
  ]
    .filter(Boolean)
    .join(', ');
}

export const templates: Record<BrowserSignInTemplate, Template> = {
  EntraId: {
    label: 'Microsoft Entra ID',
    issuerPlaceholder: 'https://login.microsoftonline.com/{tenant ID}/v2.0',
    subjectMapping: 'EntraObjectId',
    emailClaim: 'email',
    displayNameClaim: 'name',
    conditions: [],
    hint: 'Register a web application in Entra ID and use its directory (tenant) ID in the issuer. People are identified by their object ID in that tenant.',
    registration:
      'In the Microsoft Entra admin center, open App registrations, then the application’s Authentication page, and add the callback URL as a Web redirect URI. Client secrets are created under Certificates & secrets.',
    groups:
      'Add the groups claim under Token configuration. Entra sends group object IDs, and leaves the groups out for accounts in more than 200 groups, whose sign-in then fails.',
  },
  Okta: {
    label: 'Okta',
    issuerPlaceholder: 'https://{your organization}.okta.com',
    subjectMapping: 'Subject',
    emailClaim: 'email',
    displayNameClaim: 'name',
    conditions: [],
    hint: 'Create an OIDC web application in Okta and use your Okta organization or authorization server URL as the issuer.',
    registration:
      'In the Okta Admin Console, open the application under Applications and add the callback URL to its sign-in redirect URIs.',
    groups: 'Set a groups claim filter on the application’s Sign On page. Okta sends group names.',
  },
  GoogleWorkspace: {
    label: 'Google Workspace',
    issuer: 'https://accounts.google.com',
    issuerPlaceholder: 'https://accounts.google.com',
    subjectMapping: 'Subject',
    emailClaim: 'email',
    displayNameClaim: 'name',
    conditions: [{ claim: 'hd', kind: 'Equals', value: '' }],
    hint: 'Create an OAuth client of type web application in Google Cloud. Every Google account shares this issuer, so the hd condition admits only your Workspace domain.',
    registration:
      'In the Google Cloud console, open APIs & Services, then Credentials, open the OAuth client and add the callback URL to its authorized redirect URIs.',
    groups: 'Google sign-in does not send groups.',
  },
  Bundled: {
    label: 'Bundled account service',
    issuerPlaceholder: '',
    subjectMapping: 'Subject',
    emailClaim: 'email',
    displayNameClaim: 'name',
    conditions: [],
    hint: 'The account service installed with Corfedo. Create accounts for your team in its administration console.',
    registration: 'The bundled account service already accepts this callback URL.',
    groups:
      'Add a Group Membership mapper with Full group path off to the client. It sends group names and leaves the claim out for people without groups.',
  },
  Authentik: {
    label: 'Authentik',
    issuerPlaceholder: 'https://authentik.example.com/application/o/{application slug}/',
    subjectMapping: 'Subject',
    emailClaim: 'email',
    displayNameClaim: 'name',
    conditions: [],
    hint: 'Create an OAuth2/OpenID provider with a confidential client in Authentik. Keep its subject mode based on the user’s hashed ID, which provisioning sends too.',
    registration:
      'In the Authentik admin interface, open the OAuth2/OpenID provider under Applications › Providers and add the callback URL as a strict redirect URI.',
    groups: 'Authentik’s profile scope sends the groups claim with group names.',
  },
  Generic: {
    label: 'Other OpenID Connect provider',
    issuerPlaceholder: 'https://identity.example.com/realms/acme',
    subjectMapping: 'Subject',
    emailClaim: 'email',
    displayNameClaim: 'name',
    conditions: [],
    hint: 'Use the issuer URL from the provider’s discovery document (/.well-known/openid-configuration).',
    registration: 'Register the callback URL as an allowed redirect URI of the client at the provider.',
    groups: 'Values are matched exactly as the provider sends them. In Keycloak, add a Group Membership mapper with Full group path off.',
  },
};

export const templateOrder: BrowserSignInTemplate[] = ['EntraId', 'Okta', 'GoogleWorkspace', 'Authentik', 'Generic'];

/** The templates a form offers: the bundled account service first when the installation has one, or when the connection already uses it. */
export function offeredTemplates(bundled: boolean, current?: BrowserSignInTemplate): BrowserSignInTemplate[] {
  return bundled || current === 'Bundled' ? ['Bundled', ...templateOrder] : templateOrder;
}

/** A new connection to the installation's bundled account service, whose issuer and client the deployment configures. */
export function bundledDraft(provider: BrowserBundledProvider): ConnectionDraft {
  return { ...newDraft('Bundled'), issuer: provider.issuer, clientId: provider.clientId };
}

export function newDraft(template: BrowserSignInTemplate): ConnectionDraft {
  return applyTemplate(
    {
      name: '',
      template,
      issuer: '',
      clientId: '',
      clientSecret: '',
      subjectMapping: 'Subject',
      emailClaim: '',
      displayNameClaim: '',
      groupsClaim: '',
      groupsClaimAbsent: 'NoGroups',
      conditions: [],
      restricted: false,
      scopes: ['openid', 'profile', 'email'],
    },
    template,
  );
}

/** Switches the template: its mapping, fixed issuer and starting conditions replace the previous template's. */
export function applyTemplate(draft: ConnectionDraft, template: BrowserSignInTemplate): ConnectionDraft {
  const defaults = templates[template];
  return {
    ...draft,
    template,
    name: draft.name || defaults.label,
    issuer: defaults.issuer ?? (templates[draft.template].issuer ? '' : draft.issuer),
    subjectMapping: defaults.subjectMapping,
    emailClaim: defaults.emailClaim,
    displayNameClaim: defaults.displayNameClaim,
    conditions: defaults.conditions.map((condition) => ({ ...condition })),
    restricted: defaults.conditions.length > 0,
  };
}

export function draftOf(name: string, configuration: BrowserSignInConfiguration): ConnectionDraft {
  return {
    name,
    template: configuration.template,
    issuer: configuration.issuer,
    clientId: configuration.clientId,
    clientSecret: '',
    subjectMapping: configuration.subjectMapping,
    emailClaim: configuration.emailClaim ?? '',
    displayNameClaim: configuration.displayNameClaim ?? '',
    groupsClaim: configuration.groupsClaim ?? '',
    groupsClaimAbsent: configuration.groupsClaimAbsent ?? 'NoGroups',
    conditions: (configuration.conditions ?? []).map((condition) => ({ ...condition })),
    restricted: (configuration.conditions?.length ?? 0) > 0,
    scopes: [...configuration.scopes],
  };
}

export function configurationOf(draft: ConnectionDraft): BrowserSignInConfiguration {
  const groupsClaim = draft.groupsClaim.trim() || null;
  return {
    issuer: draft.issuer.trim(),
    clientId: draft.clientId.trim(),
    scopes: draft.scopes,
    template: draft.template,
    subjectMapping: draft.subjectMapping,
    emailClaim: draft.emailClaim.trim() || null,
    displayNameClaim: draft.displayNameClaim.trim() || null,
    groupsClaim,
    groupsClaimAbsent: groupsClaim ? draft.groupsClaimAbsent : null,
    conditions: draft.restricted
      ? draft.conditions.map((condition) => ({ ...condition, claim: condition.claim.trim(), value: condition.value.trim() }))
      : [],
  };
}
