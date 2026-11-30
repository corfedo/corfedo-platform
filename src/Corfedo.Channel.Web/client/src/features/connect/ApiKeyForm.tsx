import { forwardRef, useId, useMemo, useState, type FormEvent, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import type { WriteAction } from '../../app/writeAction';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { AlertCircleIcon, ChevronRightIcon, Loader2Icon } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from '@/components/ui/collapsible';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';
import { formatDate } from '../../lib/time';
import { draftNetworks, NetworkFields, type NetworkDraft } from '../settings/NetworkFields';
import { listsOverlap, maximumKeyNetworks } from '../settings/networks';
import { MultiSelect, type Choice } from '../access/Selection';
import { useSecurityScope } from '../../app/context';
import { hiddenKeyRepositoriesQuery, keyRepositoryCheckQuery, useApiKeyRepositorySource } from './queries';

const codeRead = 'corfedo:repositories:code:read';
const dependenciesRead = 'corfedo:repositories:dependencies:read';
const securityRead = 'corfedo:repositories:security:read';
const aiInvoke = 'corfedo:ai:invoke';
const capabilityLabels: Record<string, string> = {
  [codeRead]: 'Search and read code',
  [dependenciesRead]: 'Dependencies',
  [securityRead]: 'Security findings',
  [aiInvoke]: 'Ask Corfedo AI',
  'corfedo:tenant:contexts:read': 'Read saved contexts',
  'corfedo:tenant:contexts:write': 'Manage your saved contexts',
  'corfedo:tenant:workspace-contexts:write': 'Manage workspace contexts',
};
const repositoryPermissions = [
  { scope: codeRead, key: 'code', hint: 'Search code and read files.' },
  { scope: dependenciesRead, key: 'dependencies', hint: 'Packages these repositories use and where they are used.' },
  { scope: securityRead, key: 'security', hint: 'Vulnerabilities found in their dependencies and the advisories behind them.' },
] as const;

const labelOrder = Object.keys(capabilityLabels);

/** Names of a connection's permissions, repository permissions first. */
export function permissionLabels(capabilities: readonly string[]) {
  const rank = (value: string) => (labelOrder.includes(value) ? labelOrder.indexOf(value) : labelOrder.length);
  return capabilities.toSorted((a, b) => rank(a) - rank(b)).map((value) => capabilityLabels[value] ?? value);
}

export type KeyPermissions = { code: boolean; dependencies: boolean; security: boolean; ai: boolean };

/** Repository scopes of a new key; every one shares the key's repository selection. */
export function repositoryScopes(permissions: KeyPermissions) {
  return repositoryPermissions.filter((x) => permissions[x.key]).map((x) => x.scope);
}

/** The scopes of a new key. AI access needs code read, because the agent reads code through the key. */
export function keyCapabilities(permissions: KeyPermissions) {
  const repositories = repositoryScopes(permissions);
  return permissions.ai && permissions.code ? [...repositories, aiInvoke] : repositories;
}

/** The key's repository selection as the server takes it. */
export type Selection = { mode: 'All' | 'Only'; ids: string[] };
/** The selection while the form is edited: the chosen repositories with their names. */
type SelectionDraft = { mode: 'All' | 'Only'; chosen: Choice[] };
/** `networks`: the key's own allowed networks; null leaves only the workspace's list. */
export type ApiKeyDraft = { label: string; capabilities: string[]; repositories: Selection; expiresAt: Date; networks: string[] | null };
/** The key lifetimes a policy allows; without `maximumLifetimeDays` the workspace sets no maximum. */
export type ApiKeyPolicyView = { enabled: boolean; defaultLifetimeDays: number; maximumLifetimeDays?: number };
/** The most repositories one key may be limited to (the server's selection maximum). */
const maximumRepositories = 10_000;

const day = 86_400_000;
const presets = [7, 30, 90, 180, 365];

/** Expiry options: the presets and the policy default, never beyond the policy maximum when there is one. */
export function lifetimeOptions(policy: ApiKeyPolicyView) {
  return [...new Set([...presets, policy.defaultLifetimeDays])]
    .filter((days) => policy.maximumLifetimeDays === undefined || days <= policy.maximumLifetimeDays)
    .sort((a, b) => a - b);
}

/**
 * Creates a personal API key. Defaults come from the caller's key policy, and access selections stay collapsed while
 * their defaults apply; the server enforces the same policy. The parent generates the key pair and submits.
 */
export const ApiKeyForm = forwardRef<
  HTMLInputElement,
  {
    policy: ApiKeyPolicyView;
    /** The service account the key is for; without it the key is the caller's own. */
    actorId?: string;
    /** Whether Corfedo AI answers over the API in this workspace; the form offers AI access only then. */
    aiAvailable: boolean;
    /** The workspace's allowed networks when the caller may read them (null for any network), to warn about a key that works nowhere. */
    workspaceNetworks?: readonly string[] | null;
    submitting: boolean;
    /** Whether keys can be created; the visitor's own keys can be by default. */
    write?: WriteAction;
    onSubmit: (draft: ApiKeyDraft) => void;
    onCancel: () => void;
    /** Failure or limit messages rendered above the actions. */
    children?: ReactNode;
  }
>(
  (
    { policy, actorId, aiAvailable, workspaceNetworks, submitting, write = { disabled: false }, onSubmit, onCancel, children },
    labelRef,
  ) => {
    const id = useId();
    const [label, setLabel] = useState('');
    const [permissions, setPermissions] = useState<KeyPermissions>({ code: true, dependencies: true, security: false, ai: false });
    const scopes = repositoryScopes(permissions);
    const granted = { ...permissions, ai: permissions.ai && aiAvailable };
    const [repositorySelection, setRepositorySelection] = useState<SelectionDraft>({ mode: 'All', chosen: [] });
    const securityScope = useSecurityScope();
    const chosenIds = repositorySelection.mode === 'Only' ? repositorySelection.chosen.map((choice) => choice.id) : [];
    // Chosen repositories stay when a permission is removed, so adding it back keeps them; the check marks the ones it no longer covers.
    const check = useQuery({
      ...keyRepositoryCheckQuery(securityScope, scopes, chosenIds, actorId),
      enabled: chosenIds.length > 0 && scopes.length > 0,
      placeholderData: (previous) => previous,
    });
    const unavailable = chosenIds.length && scopes.length ? new Set(chosenIds.filter((id) => check.data?.has(id))) : new Set<string>();
    const lifetimes = useMemo(() => lifetimeOptions(policy), [policy]);
    const [lifetime, setLifetime] = useState(String(policy.defaultLifetimeDays));
    const [attempted, setAttempted] = useState(false);
    const [networkDraft, setNetworkDraft] = useState<NetworkDraft>({ restricted: false, text: '' });
    const networks = draftNetworks(networkDraft, maximumKeyNetworks);
    const expiresAt = new Date(Date.now() + Number(lifetime) * day);
    const errors = {
      label: label.trim() ? undefined : 'Enter a label so you can recognise this key later.',
      permissions: scopes.length ? undefined : 'Choose at least one permission.',
      repositories:
        repositorySelection.mode === 'Only' && !repositorySelection.chosen.length
          ? 'Choose at least one repository.'
          : unavailable.size
            ? 'Remove the repositories these permissions do not cover.'
            : undefined,
      networks: networks.problem,
    };
    const [accessOpen, setAccessOpen] = useState(false);
    const accessInvalid = attempted && !!(errors.repositories || errors.permissions || errors.networks);
    const submit = (event: FormEvent) => {
      event.preventDefault();
      setAttempted(true);
      if (Object.values(errors).some(Boolean)) {
        if (!errors.label) setAccessOpen(true);
        return;
      }
      onSubmit({
        label: label.trim(),
        capabilities: keyCapabilities(granted),
        expiresAt,
        networks: networks.networks,
        repositories: { mode: repositorySelection.mode, ids: repositorySelection.chosen.map((choice) => choice.id) },
      });
    };
    const show = (message?: string) => (attempted ? message : undefined);
    const set = (key: keyof KeyPermissions, checked: boolean) =>
      setPermissions((current) => ({ ...current, [key]: checked, ...(key === 'code' && !checked ? { ai: false } : {}) }));
    const summary = [
      permissionLabels(keyCapabilities(granted)).join(', ') || 'No permissions',
      repositorySelection.mode === 'All'
        ? 'all repositories'
        : repositorySelection.chosen.length === 1
          ? '1 repository'
          : `${repositorySelection.chosen.length} repositories`,
      ...(networkDraft.restricted ? ['limited networks'] : []),
    ].join(' · ');
    const worksNowhere =
      !networks.problem && networks.networks && workspaceNetworks && listsOverlap(networks.networks, workspaceNetworks) === false;
    return (
      <form noValidate onSubmit={submit} className="grid gap-4" aria-busy={submitting}>
        <Field id={`${id}-label`} label="Label" hint="Where the key is used, for example “billing-worker CI”." error={show(errors.label)}>
          <Input
            ref={labelRef}
            id={`${id}-label`}
            value={label}
            onChange={(event) => setLabel(event.target.value)}
            maxLength={100}
            autoComplete="off"
            aria-invalid={!!show(errors.label)}
            aria-describedby={`${id}-label-hint`}
            className="max-w-[30rem]"
          />
        </Field>

        <Field
          id={`${id}-expiry`}
          label="Expires after"
          hint={
            <>
              Expires on <time dateTime={expiresAt.toISOString()}>{formatDate(expiresAt)}</time>.
              {policy.maximumLifetimeDays !== undefined && <> Your workspace allows at most {policy.maximumLifetimeDays} days.</>}
            </>
          }
        >
          <NativeSelect
            id={`${id}-expiry`}
            value={lifetime}
            onChange={(event) => setLifetime(event.target.value)}
            aria-describedby={`${id}-expiry-hint`}
            className="w-40"
          >
            {lifetimes.map((days) => (
              <NativeSelectOption key={days} value={String(days)}>
                {days} days
              </NativeSelectOption>
            ))}
          </NativeSelect>
        </Field>

        <Collapsible open={accessOpen || accessInvalid} onOpenChange={setAccessOpen} className="grid gap-4">
          <CollapsibleTrigger asChild>
            <button type="button" className="group flex w-fit items-center gap-1.5 rounded-sm text-left">
              <ChevronRightIcon
                className="size-4 text-muted-foreground transition-transform group-data-[state=open]:rotate-90"
                aria-hidden="true"
              />
              <span className="font-medium">Access</span>
              <span className="text-muted-foreground">{summary}</span>
            </button>
          </CollapsibleTrigger>
          <CollapsibleContent className="grid gap-4 pl-5.5">
            <fieldset className="grid gap-4">
              <legend className="sr-only">Permissions</legend>
              <PermissionGroup title="Repositories">
                <SelectionField
                  actorId={actorId}
                  scopes={scopes}
                  value={repositorySelection}
                  onChange={setRepositorySelection}
                  unavailable={unavailable}
                  error={show(errors.repositories)}
                />
                <div role="group" aria-label="Repository permissions" className="grid gap-2 pt-1">
                  {repositoryPermissions.map((x) => (
                    <PermissionCheckbox
                      key={x.key}
                      label={capabilityLabels[x.scope]}
                      hint={x.hint}
                      checked={permissions[x.key]}
                      onChange={(checked) => set(x.key, checked)}
                    />
                  ))}
                  <FieldError message={show(errors.permissions)} />
                </div>
              </PermissionGroup>
              <PermissionGroup title="AI">
                {aiAvailable ? (
                  <PermissionCheckbox
                    label={capabilityLabels[aiInvoke]}
                    checked={permissions.ai && permissions.code}
                    disabled={!permissions.code}
                    hint={
                      permissions.code
                        ? 'Ask questions about the selected repositories and read the answers.'
                        : 'Needs Search and read code.'
                    }
                    onChange={(checked) => set('ai', checked)}
                  />
                ) : (
                  <p className="max-w-xl text-muted-foreground">Corfedo AI is turned off for API keys in this workspace.</p>
                )}
              </PermissionGroup>
              <PermissionGroup title="Allowed networks" note="Where the key can be used from, within the networks the workspace allows.">
                <NetworkFields
                  draft={networkDraft}
                  onChange={setNetworkDraft}
                  anyLabel="Any network the workspace allows"
                  maximum={maximumKeyNetworks}
                  problem={show(errors.networks)}
                />
                {worksNowhere && (
                  <p role="alert" className="max-w-xl text-warning">
                    This key won’t work from any network. None of these networks are allowed for the workspace.
                  </p>
                )}
              </PermissionGroup>
            </fieldset>
          </CollapsibleContent>
        </Collapsible>

        {children}
        <div className="flex flex-wrap gap-2">
          <WriteButton action={write} type="submit" disabled={submitting}>
            {submitting && <Loader2Icon className="animate-spin" aria-hidden="true" />}
            {submitting ? 'Creating key…' : 'Create key'}
          </WriteButton>
          <Button type="button" variant="outline" onClick={onCancel} disabled={submitting}>
            Cancel
          </Button>
        </div>
      </form>
    );
  },
);
ApiKeyForm.displayName = 'ApiKeyForm';

export function Field({
  id,
  label,
  hint,
  error,
  children,
}: {
  id: string;
  label: string;
  hint?: ReactNode;
  error?: string;
  children: ReactNode;
}) {
  return (
    <div className="grid gap-1.5">
      <Label htmlFor={id}>{label}</Label>
      {children}
      {hint && (
        <p id={`${id}-hint`} className="max-w-xl text-muted-foreground">
          {hint}
        </p>
      )}
      <FieldError message={error} />
    </div>
  );
}

function FieldError({ message }: { message?: string }) {
  if (!message) return null;
  return (
    <p role="alert" className="flex items-center gap-1.5 text-danger">
      <AlertCircleIcon className="size-4" aria-hidden="true" />
      {message}
    </p>
  );
}

function PermissionCheckbox({
  label,
  hint,
  checked,
  disabled,
  onChange,
}: {
  label: string;
  hint: string;
  checked: boolean;
  disabled?: boolean;
  onChange: (checked: boolean) => void;
}) {
  return (
    <label className={`flex max-w-xl gap-2.5 ${disabled ? 'cursor-not-allowed opacity-60' : 'cursor-pointer'}`}>
      <Checkbox className="mt-0.5" checked={checked} disabled={disabled} onCheckedChange={(value) => onChange(value === true)} />
      <span className="grid">
        <span>{label}</span>
        <span className="text-muted-foreground">{hint}</span>
      </span>
    </label>
  );
}

/** One part of a key's access: a title, an optional note and its choices. */
function PermissionGroup({ title, note, children }: { title: string; note?: string; children: ReactNode }) {
  return (
    <div role="group" aria-label={title} className="grid gap-2">
      <div>
        <p className="font-medium">{title}</p>
        {note && <p className="text-muted-foreground">{note}</p>}
      </div>
      {children}
    </div>
  );
}

/**
 * All repositories, or the chosen ones as chips with Add, which searches the repositories the key may be limited to. For a service
 * account, its repositories the caller cannot see are counted, not listed.
 */
function SelectionField({
  actorId,
  scopes,
  value,
  onChange,
  unavailable,
  error,
}: {
  actorId?: string;
  scopes: string[];
  value: SelectionDraft;
  onChange: (value: SelectionDraft) => void;
  unavailable: ReadonlySet<string>;
  error?: string;
}) {
  const scope = useSecurityScope();
  const source = useApiKeyRepositorySource(scopes, actorId);
  const only = value.mode === 'Only' && scopes.length > 0;
  const hidden = useQuery({ ...hiddenKeyRepositoriesQuery(scope, scopes, actorId ?? ''), enabled: only && !!actorId });
  return (
    <fieldset className="grid gap-3">
      <legend className="sr-only">Repositories</legend>
      <RadioGroup
        value={value.mode}
        onValueChange={(mode) => onChange({ ...value, mode: mode as SelectionDraft['mode'] })}
        className="gap-2"
      >
        <label className="flex cursor-pointer items-center gap-2.5">
          <RadioGroupItem value="All" />
          {actorId ? 'All repositories the account can access' : 'All repositories I can access'}
        </label>
        <label className="flex cursor-pointer items-center gap-2.5">
          <RadioGroupItem value="Only" />
          Only selected repositories
        </label>
      </RadioGroup>
      {only && (
        <div className="ml-6.5 grid max-w-xl gap-2">
          <MultiSelect
            label="Repositories"
            source={source}
            value={value.chosen}
            onChange={(chosen) => onChange({ mode: 'Only', chosen })}
            limit={maximumRepositories}
            unavailable={(choice) => unavailable.has(choice.id)}
          />
          {unavailable.size > 0 && (
            <div role="status" className="flex flex-wrap items-center gap-2 text-warning">
              <AlertCircleIcon className="size-4" aria-hidden="true" />
              {unavailable.size === 1
                ? 'One chosen repository is not available with these permissions.'
                : `${unavailable.size.toLocaleString('en-US')} chosen repositories are not available with these permissions.`}
              <Button
                type="button"
                variant="link"
                size="sm"
                className="h-auto px-0"
                onClick={() => onChange({ mode: 'Only', chosen: value.chosen.filter((choice) => !unavailable.has(choice.id)) })}
              >
                Remove unavailable
              </Button>
            </div>
          )}
          {!!hidden.data && (
            <p className="text-muted-foreground">
              {hidden.data === 1
                ? 'One more repository of this account is not listed because you cannot see it.'
                : `${hidden.data.toLocaleString('en-US')} more repositories of this account are not listed because you cannot see them.`}
            </p>
          )}
        </div>
      )}
      <FieldError message={error} />
    </fieldset>
  );
}
