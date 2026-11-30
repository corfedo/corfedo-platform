import { useId, useState, type FormEvent } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { EllipsisIcon } from 'lucide-react';
import {
  browserCreateAiProfile,
  browserSetAiDefaultProfile,
  browserUpdateAiProfile,
  type BrowserAiManagedProfile,
  type BrowserAiManagedProfiles,
  type BrowserAiProfileSettings,
  type BrowserAiProvider,
} from '../../api/generated';
import { nameFailure, responseData, revisionChanged } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { FormRow, FormRows } from '../../components/corfedo/FormRows';
import { SavedStatus } from '../../components/corfedo/SettingRows';
import { WriteButton, WriteMenuItem } from '../../components/corfedo/WriteButton';
import { useDialog } from '../../components/corfedo/dialogs';
import { Callout, Failure, Loading, PageTitle, Section, settingsChanged } from '../../components/Primitives';
import { AvailabilityFields, ModelInput, modelHint, ProviderSelect, UnknownLimits } from './ProfileFields';
import {
  delegate,
  draftOf,
  profileNumbers,
  runScript,
  scriptsWithoutTools,
  settingsOf,
  stopLimits,
  toolAreas,
  toolName,
  withTool,
  writeFiles,
  type ProfileDraft,
  type ProfileNumber,
} from './profileSettings';
import { DeleteProfile } from './ProfilesPage';
import { aiSettingsKeys, managedProfilesQuery, providersQuery, refreshAiSettings } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { Input } from '@/components/ui/input';
import { Switch } from '@/components/ui/switch';
import { Textarea } from '@/components/ui/textarea';

const trail = (
  <Link to="/settings/ai/profiles" className="hover:underline">
    Profiles
  </Link>
);

/** What the page says after a save of the form: that it saved, or that the profile changed meanwhile and the form shows it now. */
type Notice = 'saved' | 'changed' | undefined;

/**
 * `/settings/ai/profiles/new` and `/settings/ai/profiles/:profileId`: the profile as one form by area. Saving an existing profile publishes
 * the next version when its name or settings changed, together with its availability; answers in progress keep their version.
 */
export function ProfileEditorPage({ profileId }: { profileId?: string }) {
  const scope = useSecurityScope();
  const profiles = useQuery(managedProfilesQuery(scope));
  const providers = useQuery(providersQuery(scope));
  const [notice, setNotice] = useState<Notice>();
  const title = profileId ? (profiles.data?.profiles.find((item) => item.profileId === profileId)?.name ?? 'Profile') : 'Create profile';
  if (profiles.isPending || providers.isPending)
    return (
      <>
        <PageTitle title={title} trail={trail} />
        <Loading>Loading profile…</Loading>
      </>
    );
  if (profiles.isError || providers.isError)
    return (
      <>
        <PageTitle title={title} trail={trail} />
        <Failure
          error={profiles.error ?? providers.error}
          retry={() => {
            void profiles.refetch();
            void providers.refetch();
          }}
        />
      </>
    );
  const profile = profileId ? profiles.data.profiles.find((item) => item.profileId === profileId) : undefined;
  if (profileId && !profile)
    return (
      <>
        <PageTitle title="Profile" trail={trail} />
        <p className="text-muted-foreground">This profile does not exist.</p>
      </>
    );
  // A saved or reloaded profile has a new revision, which starts the form again from it.
  return (
    <ProfileForm
      key={`${profileId}:${profile?.revision}`}
      profile={profile}
      providers={providers.data.providers}
      settingsRevision={profiles.data.settingsRevision}
      notice={notice}
      onNotice={setNotice}
    />
  );
}

function ProfileForm({
  profile,
  providers,
  settingsRevision,
  notice,
  onNotice,
}: {
  profile?: BrowserAiManagedProfile;
  providers: BrowserAiProvider[];
  settingsRevision: string;
  notice: Notice;
  onNotice: (notice: Notice) => void;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction();
  const navigate = useNavigate();
  const id = useId();
  const menu = useDialog<'delete'>();
  const [draft, setDraft] = useState(() => draftOf(profile, providers));
  const [problem, setProblem] = useState<string>();
  const set = <K extends keyof ProfileDraft>(key: K, value: ProfileDraft[K]) => {
    setDraft((current) => ({ ...current, [key]: value }));
    if (notice) onNotice(undefined);
  };
  const setNumber = (field: ProfileNumber, value: string) => set('numbers', { ...draft.numbers, [field]: value });
  const tools = draft.tools,
    has = (name: string) => tools.includes(name);
  const provider = providers.find((item) => item.providerConnectionId === draft.providerConnectionId);
  const groupIds = draft.availability === 'Groups' ? draft.groups.map((group) => group.id) : [];
  const save = useMutation({
    mutationFn: (settings: BrowserAiProfileSettings) =>
      scope.run((signal) =>
        responseData(
          profile
            ? browserUpdateAiProfile({
                client: scope.client,
                signal,
                headers: scope.headers,
                path: { profileId: profile.profileId },
                body: { name: draft.name.trim(), settings, availability: draft.availability, groupIds, expectedRevision: profile.revision },
              })
            : browserCreateAiProfile({
                client: scope.client,
                signal,
                headers: scope.headers,
                body: { name: draft.name.trim(), settings, availability: draft.availability, groupIds },
              }),
        ),
      ),
    onSuccess: (saved) => {
      if (!profile) {
        refreshAiSettings(scope);
        void navigate({ to: '/settings/ai/profiles' });
        return;
      }
      scope.queries.setQueryData(
        aiSettingsKeys.profiles(scope),
        (current: BrowserAiManagedProfiles | undefined) =>
          current && {
            ...current,
            profiles: current.profiles.map((item) => (item.profileId === saved.profileId ? saved : item)),
          },
      );
      refreshAiSettings(scope);
      onNotice('saved');
    },
    onError: (error) => {
      if (revisionChanged(error)) onNotice('changed');
    },
  });
  const makeDefault = useMutation({
    mutationFn: (profileId: string | undefined) =>
      scope.run((signal) =>
        responseData(
          browserSetAiDefaultProfile({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: { profileId, expectedRevision: settingsRevision },
          }),
        ),
      ),
    onSettled: () => refreshAiSettings(scope),
  });
  const failure = nameFailure(save.error);
  const submit = (event: FormEvent) => {
    event.preventDefault();
    const settings = settingsOf(draft);
    if (typeof settings === 'string') {
      setProblem(settings);
      return;
    }
    setProblem(undefined);
    save.mutate(settings);
  };
  const number = (field: ProfileNumber, nested?: boolean) => {
    const { label, hint } = profileNumbers[field];
    return (
      <FormRow key={field} id={`${id}-${field}`} label={label} hint={hint} nested={nested}>
        <Input
          id={`${id}-${field}`}
          inputMode="numeric"
          value={draft.numbers[field]}
          onChange={(event) => setNumber(field, event.target.value)}
          className="w-28 tabular"
          aria-describedby={hint ? `${id}-${field}-hint` : undefined}
        />
      </FormRow>
    );
  };
  const toggle = (control: string, name: string) => (
    <Switch
      id={control}
      checked={has(name)}
      aria-describedby={`${control}-hint`}
      onCheckedChange={(next) => set('tools', withTool(tools, name, next))}
    />
  );
  const title = profile?.name ?? 'Create profile';
  return (
    <div className="max-w-3xl">
      {profile ? (
        <PageTitle
          title={title}
          page={`${title} · Profiles`}
          trail={trail}
          badges={profile.isDefault && <Badge>Default</Badge>}
          actions={
            <DropdownMenu>
              <DropdownMenuTrigger asChild>
                <Button variant="ghost" size="icon" aria-label={`More actions for ${profile.name}`}>
                  <EllipsisIcon />
                </Button>
              </DropdownMenuTrigger>
              <DropdownMenuContent align="end" onCloseAutoFocus={menu.menuClosed}>
                {profile.isDefault ? (
                  <WriteMenuItem action={write} onSelect={() => makeDefault.mutate(undefined)}>
                    Remove as default
                  </WriteMenuItem>
                ) : (
                  <WriteMenuItem action={write} onSelect={() => makeDefault.mutate(profile.profileId)}>
                    Make default
                  </WriteMenuItem>
                )}
                <DropdownMenuSeparator />
                <DropdownMenuItem variant="destructive" onSelect={() => menu.choose('delete')}>
                  Delete profile
                </DropdownMenuItem>
              </DropdownMenuContent>
            </DropdownMenu>
          }
        >
          Version {profile.version}. Saving publishes the next version. Answers in progress keep theirs.
        </PageTitle>
      ) : (
        <PageTitle title={title} trail={trail}>
          Members choose this profile when they ask a question.
        </PageTitle>
      )}
      {makeDefault.isError && <Failure error={makeDefault.error} title="The default profile was not changed" />}
      {notice === 'changed' && (
        <Callout tone="warning" alert className="mb-8" title={`${settingsChanged}.`}>
          The form shows the current settings.
        </Callout>
      )}
      {provider && !provider.enabled && (
        <Callout tone="warning" className="mb-8" title="The provider is disabled, so this profile cannot answer." />
      )}

      <form noValidate onSubmit={submit} aria-label={title} aria-busy={save.isPending} className="grid gap-8">
        <Section title="Profile" className="mb-0">
          <FormRows>
            <FormRow id={`${id}-name`} label="Name" error={failure.name}>
              <Input
                id={`${id}-name`}
                className="max-w-md"
                value={draft.name}
                onChange={(event) => set('name', event.target.value)}
                maxLength={200}
                autoComplete="off"
                aria-invalid={!!failure.name}
              />
            </FormRow>
            <FormRow id={`${id}-description`} label="Description" hint="Shown to members when they choose a profile.">
              <Textarea
                id={`${id}-description`}
                rows={2}
                value={draft.description}
                maxLength={1000}
                onChange={(event) => set('description', event.target.value)}
                aria-describedby={`${id}-description-hint`}
              />
            </FormRow>
          </FormRows>
        </Section>

        <Section title="Model" className="mb-0">
          <FormRows>
            <FormRow id={`${id}-provider`} label="Provider">
              <ProviderSelect
                id={`${id}-provider`}
                providers={providers}
                value={draft.providerConnectionId}
                onChange={(value) => set('providerConnectionId', value)}
              />
            </FormRow>
            <FormRow id={`${id}-model`} label="Model" hint={modelHint(provider)}>
              <ModelInput
                id={`${id}-model`}
                className="max-w-md"
                provider={provider}
                value={draft.model}
                onChange={(value) => set('model', value)}
              />
              <UnknownLimits provider={provider} models={[draft.model, ...(has(delegate) ? [draft.subagentModel] : [])]} />
            </FormRow>
            <FormRow id={`${id}-instructions`} label="Instructions" hint="Optional. Added to every answer this profile gives.">
              <Textarea
                id={`${id}-instructions`}
                rows={5}
                value={draft.instructions}
                maxLength={4000}
                onChange={(event) => set('instructions', event.target.value)}
                aria-describedby={`${id}-instructions-hint`}
              />
            </FormRow>
            {number('contextThresholdPercent')}
          </FormRows>
        </Section>

        <Section title="Tools" className="mb-0" description="What the profile reads while it answers.">
          <FormRows>
            {toolAreas.map((area) => (
              <FormRow key={area.name} id={`${id}-${area.name}`} label={area.name} group>
                <div className="grid gap-x-6 gap-y-2.5 sm:grid-cols-2">
                  {area.tools.map((tool) => (
                    <label key={tool} className="flex w-fit cursor-pointer items-center gap-2.5">
                      <Checkbox checked={has(tool)} onCheckedChange={(value) => set('tools', withTool(tools, tool, value === true))} />
                      {toolName(tool)}
                    </label>
                  ))}
                </div>
              </FormRow>
            ))}
          </FormRows>
        </Section>

        <Section title="Scripts" className="mb-0">
          <FormRows>
            <FormRow
              id={`${id}-scripts`}
              label="Run scripts"
              hint="The model writes scripts that call the tools above for many items in one step."
              toggle={toggle(`${id}-scripts`, runScript)}
            >
              {scriptsWithoutTools(tools) && <Callout tone="warning">No tool above is chosen, so answers are not offered scripts.</Callout>}
            </FormRow>
            {has(runScript) && number('scriptCallsPerRun', true)}
          </FormRows>
        </Section>

        <Section title="Files" className="mb-0">
          <FormRows>
            <FormRow
              id={`${id}-files`}
              label="Write files"
              toggle={toggle(`${id}-files`, writeFiles)}
              hint="The model creates and edits files in the conversation and attaches them to its answer. Answers read files added to the conversation either way."
            />
          </FormRows>
        </Section>

        <Section title="Subagents" className="mb-0">
          <FormRows>
            <FormRow
              id={`${id}-delegate`}
              label="Delegate to subagents"
              toggle={toggle(`${id}-delegate`, delegate)}
              hint="The model hands parts of a question to subagents, which work on them at the same time."
            />
            {has(delegate) && (
              <>
                <FormRow
                  id={`${id}-subagent`}
                  label="Subagent model"
                  nested
                  hint="Optional. Subagents use the main model when it is empty."
                >
                  <ModelInput
                    id={`${id}-subagent`}
                    className="max-w-md"
                    provider={provider}
                    value={draft.subagentModel}
                    onChange={(value) => set('subagentModel', value)}
                  />
                </FormRow>
                {number('maximumSubagentDepth', true)}
                {number('maximumSubagentFanOut', true)}
              </>
            )}
          </FormRows>
        </Section>

        <Section title="Limits" className="mb-0" description="Each answer stops when it reaches one of these.">
          <FormRows>
            {stopLimits.map((field) => number(field))}
            <FormRow id={`${id}-cost`} label="Cost cap per answer ($)" hint="Optional. Needs a price for every model the profile uses.">
              <Input
                id={`${id}-cost`}
                inputMode="decimal"
                value={draft.costCap}
                onChange={(event) => set('costCap', event.target.value)}
                className="w-28 tabular"
                aria-describedby={`${id}-cost-hint`}
              />
            </FormRow>
          </FormRows>
        </Section>

        <Section title="Available to" className="mb-0">
          <FormRows>
            <FormRow id={`${id}-available`} label="Members who can choose it" hint="Administrators can always use every profile." group>
              <AvailabilityFields
                availability={draft.availability}
                groups={draft.groups}
                onAvailability={(value) => set('availability', value)}
                onGroups={(value) => set('groups', value)}
              />
            </FormRow>
          </FormRows>
        </Section>

        <div className="grid gap-3">
          {problem && (
            <p role="alert" className="text-danger">
              {problem}
            </p>
          )}
          {failure.other != null && !revisionChanged(failure.other) && (
            <Failure className="my-0" error={failure.other} title="The profile was not saved" />
          )}
          <div className="flex items-center gap-2">
            <WriteButton action={write} type="submit" disabled={save.isPending}>
              {save.isPending ? 'Saving…' : profile ? 'Save' : 'Create profile'}
            </WriteButton>
            <Button asChild variant="outline">
              <Link to="/settings/ai/profiles">Cancel</Link>
            </Button>
            {notice === 'saved' && (
              <span className="ml-2">
                <SavedStatus />
              </span>
            )}
          </div>
        </div>
      </form>
      {profile && menu.shown === 'delete' && (
        <DeleteProfile profile={profile} onClose={menu.close} onDeleted={() => void navigate({ to: '/settings/ai/profiles' })} />
      )}
    </div>
  );
}
