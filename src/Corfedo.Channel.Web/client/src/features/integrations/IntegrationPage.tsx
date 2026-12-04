import { useId, useState, type ReactNode } from 'react';
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { AlertTriangleIcon, EllipsisIcon } from 'lucide-react';
import {
  browserChangeIntegration,
  browserRemoveIntegrationLink,
  browserResumeIntegration,
  browserSuspendIntegration,
  browserUninstallIntegration,
  type BrowserIntegration,
  type BrowserIntegrationChange,
  type BrowserIntegrationLink,
  type BrowserQuestionHealth,
  type BrowserWorkspaceChannel,
} from '../../api/generated';
import { BrowserError, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { useHandoff } from '../../app/handoff';
import { Callout, Failure, Loading, PageTitle, Section, Status } from '../../components/Primitives';
import { Pager, useSectionPages } from '../../components/corfedo/Pager';
import { CopyButton } from '../../components/corfedo/CodeSnippet';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable, cellLink, type Column } from '../../components/corfedo/DataTable';
import { useDialog } from '../../components/corfedo/dialogs';
import { RadioOptions } from '../../components/corfedo/RadioOptions';
import { SegmentedControl } from '../../components/corfedo/SegmentedControl';
import { DialogSetting, SettingDialog, SettingRow, SettingRows, type SettingDialogClose } from '../../components/corfedo/SettingRows';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { ago, formatDate, formatDateTime } from '../../lib/time';
import { Field } from '../connect/ApiKeyForm';
import { profilesQuery } from '../conversations/data/queries';
import { tenantQuery } from '../access/queries';
import { MultiSelect, type Choice, type ChoiceSource } from '../access/Selection';
import { runScopes } from '../runs/model';
import { traceLevelsQuery } from '../runs/queries';
import {
  appStatusLabels,
  channelModeText,
  channelOptions,
  matchChannels,
  maximumChannels,
  installationState,
  noChannels,
  noMessages,
  profileWarning,
  questionDetail,
  questionSourceLabels,
  questionStatus,
  removeConsequence,
  unansweredQuestion,
} from './integrations';
import { ProviderIcon, RepositoryChoice, SetupLink, StateBadge } from './parts';
import { providers, type IntegrationProviderUi } from './providers';
import {
  deliveryHealthInterval,
  integrationKeys,
  refreshIntegrations,
  deliveryHealthQuery,
  integrationChannelsQuery,
  integrationLinksQuery,
  integrationQuery,
} from './queries';
import { Button } from '@/components/ui/button';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';
import { repositoryParam } from '../repositories/address';
import { NotFound } from '../../components/corfedo/NotFound';

const trail = (
  <Link to="/settings/integrations" className="hover:underline">
    Integrations
  </Link>
);

/** The most questions delivery health returns (`GetIntegrationDeliveryHealthRequest.MaximumEntries`). */
const maximumQuestions = 50;

type Panel = { kind: 'suspend' | 'remove' } | { kind: 'remove-link'; link: BrowserIntegrationLink };

/**
 * `/settings/integrations/:integrationId`: one integration. The sections are shared; what one provider
 * names or has alone comes from its module in `providers/`.
 */
export function IntegrationPage({ integrationId }: { integrationId: string }) {
  const scope = useSecurityScope();
  const query = useQuery(integrationQuery(scope, integrationId));
  if (query.isPending)
    return (
      <>
        <PageTitle title="Integration" trail={trail} />
        <Loading>Loading integration…</Loading>
      </>
    );
  if (query.error instanceof BrowserError && query.error.status === 404)
    return (
      <NotFound title="Integration not found" action={<Link to="/settings/integrations">All integrations</Link>}>
        It doesn’t exist in this workspace.
      </NotFound>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="Integration" trail={trail} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return <Integration entry={query.data} />;
}

/** Stores the installation the server returned and refreshes the reads that follow it. */
function useStore() {
  const scope = useSecurityScope();
  return (saved: BrowserIntegration) => {
    scope.queries.setQueryData(integrationKeys.installation(scope, saved.summary.installationId), saved);
    refreshIntegrations(scope);
  };
}

/** Saves the installation's settings with one part changed; the others are sent as they are. */
function change(
  scope: ReturnType<typeof useSecurityScope>,
  entry: BrowserIntegration,
  patch: Partial<Omit<BrowserIntegrationChange, 'expectedRevision'>>,
) {
  const body: BrowserIntegrationChange = {
    expectedRevision: entry.summary.revision,
    profileId: entry.profile?.profileId ?? null,
    selectionMode: entry.selection.mode,
    repositoryIds: entry.selection.repositoryIds,
    channels: entry.channels,
    channelMode: entry.channelMode,
    ...patch,
  };
  return scope.run((signal) =>
    responseData(
      browserChangeIntegration({
        client: scope.client,
        signal,
        headers: scope.headers,
        path: { installationId: entry.summary.installationId },
        body,
      }),
    ),
  );
}

function Integration({ entry }: { entry: BrowserIntegration }) {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const store = useStore();
  const { summary } = entry;
  const uninstalled = summary.status === 'Uninstalled';
  const writable = offered(write) && !uninstalled;
  // The install callback opens this page once with the installation it completed.
  const added = useHandoff('integrationInstalled') === summary.installationId;
  const ui = providers[summary.provider];
  const parts = ui.useInstallation?.(entry, writable) ?? {};
  const dialog = useDialog<Panel>();
  const { shown: panel, close } = dialog;
  const state = useMutation({
    mutationFn: (action: 'suspend' | 'resume') =>
      scope.run((signal) =>
        responseData(
          (action === 'suspend' ? browserSuspendIntegration : browserResumeIntegration)({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { installationId: summary.installationId },
            body: { expectedRevision: summary.revision },
          }),
        ),
      ),
    onSuccess: store,
  });
  const installedBy = entry.installedByName ?? 'a former member';
  const traces = runScopes(useQuery(traceLevelsQuery(scope)).data?.access).all;
  const manageAi = useQuery(tenantQuery(scope)).data?.permissions.includes('AiManage') ?? false;
  return (
    <div className="max-w-3xl">
      <PageTitle
        title={summary.externalWorkspaceName}
        page={`${summary.externalWorkspaceName} · Integrations`}
        trail={trail}
        icon={<ProviderIcon provider={summary.provider} className="size-6" />}
        badges={<StateBadge state={installationState(summary)} />}
        actions={
          writable && (
            <DropdownMenu>
              <DropdownMenuTrigger asChild>
                <Button variant="ghost" size="icon" aria-label={`More actions for ${summary.externalWorkspaceName}`}>
                  <EllipsisIcon />
                </Button>
              </DropdownMenuTrigger>
              <DropdownMenuContent align="end" onCloseAutoFocus={dialog.menuClosed}>
                {parts.menuItems}
                {summary.status === 'Active' && (
                  <DropdownMenuItem onSelect={() => dialog.choose({ kind: 'suspend' })}>Suspend</DropdownMenuItem>
                )}
                <DropdownMenuItem variant="destructive" onSelect={() => dialog.choose({ kind: 'remove' })}>
                  Remove
                </DropdownMenuItem>
              </DropdownMenuContent>
            </DropdownMenu>
          )
        }
      >
        {ui.workspace}
      </PageTitle>
      {state.isError && state.variables === 'resume' && <Failure error={state.error} title="The integration was not resumed" />}
      {parts.notice}
      <StateCallout
        entry={entry}
        ui={ui}
        writable={uninstalled ? offered(write) : writable}
        added={added}
        provider={parts.callout}
        manageAi={manageAi}
        traces={traces}
        resume={
          <WriteButton
            action={write}
            variant="outline"
            className="border-current bg-transparent"
            disabled={state.isPending}
            onClick={() => state.mutate('resume')}
          >
            {state.isPending ? 'Resuming…' : 'Resume'}
          </WriteButton>
        }
      />

      {!uninstalled && (
        <Section title="How people ask">
          <p className="max-w-[75ch]">{ui.howPeopleAsk(summary.app.name, entry.channelMode !== 'Off')}</p>
        </Section>
      )}

      <Section title="Details">
        <SettingRows>
          <SettingRow name="Added" value={`${formatDateTime(summary.installedAt)} by ${installedBy}`} />
          <SettingRow
            name={ui.app}
            value={
              <span className="inline-flex flex-wrap items-center gap-2">
                <span className="text-foreground">{summary.app.name}</span>
                {!summary.app.own && 'Provided by Corfedo'}
                {summary.app.disabled && <StateBadge state={appStatusLabels.Disabled} />}
              </span>
            }
            action={
              summary.app.own && (
                <Button asChild variant="outline" size="sm">
                  <Link to={ui.routes.app} params={{ appId: summary.app.appId }}>
                    App settings
                  </Link>
                </Button>
              )
            }
          />
          <SettingRow
            name={ui.workspaceId}
            value={<span className="font-mono text-code">{summary.externalWorkspaceId}</span>}
            action={
              <CopyButton
                text={summary.externalWorkspaceId}
                label="Copy"
                aria-label={`Copy the ${ui.workspaceId.charAt(0).toLowerCase()}${ui.workspaceId.slice(1)}`}
              />
            }
          />
        </SettingRows>
      </Section>

      <Section
        title="Access"
        description={`The repositories Corfedo may use for answers in ${ui.chat}. People only get what they can read themselves.`}
      >
        <SettingRows>
          <DialogSetting
            name="Repositories"
            label="Change repositories"
            writable={writable}
            value={<SelectionValue entry={entry} />}
            dialog={(close) => <ChangeAccess entry={entry} onClose={close} />}
          />
        </SettingRows>
      </Section>

      <Section title="Answers" description={`How Corfedo answers in ${ui.chat}, and where.`}>
        <SettingRows>
          <DialogSetting
            name="Profile"
            label="Change profile"
            writable={writable}
            value={<ProfileValue entry={entry} />}
            dialog={(close) => <ChangeProfile entry={entry} onClose={close} />}
          />
          <DialogSetting
            name="Answers in"
            label="Change where it answers"
            writable={writable}
            value={<ChannelsValue entry={entry} ui={ui} />}
            dialog={(close) => <ChangeChannels entry={entry} ui={ui} onClose={close} />}
          />
          {parts.answers}
        </SettingRows>
      </Section>

      <Activity entry={entry} ui={ui} />
      {/* Removing the integration removes its links, which the callout says. */}
      {!uninstalled && (
        <LinkedAccounts entry={entry} ui={ui} writable={writable} onRemove={(link) => dialog.open({ kind: 'remove-link', link })} />
      )}

      {panel?.kind === 'suspend' && (
        <ConfirmDialog
          write={write}
          title={`Suspend ${summary.externalWorkspaceName}?`}
          action="Suspend"
          pendingAction="Suspending…"
          destructive
          description={
            <p>
              People in the {ui.workspace} {summary.externalWorkspaceName} get no answers until you resume it. Answers in progress stop.
            </p>
          }
          pending={state.isPending}
          error={state.variables === 'suspend' ? (state.error ?? undefined) : undefined}
          errorTitle="The integration was not suspended"
          onConfirm={() => state.mutate('suspend', { onSuccess: close })}
          onClose={close}
        />
      )}
      {panel?.kind === 'remove' && <Remove entry={entry} ui={ui} onClose={close} />}
      {panel?.kind === 'remove-link' && <RemoveLink entry={entry} ui={ui} link={panel.link} onClose={close} />}
    </div>
  );
}

/**
 * The integration's one callout, in the order of its state (`installationState`): removed, suspended and a disabled app are shared, a
 * provider's own states come from its module, then a completed add.
 */
function StateCallout({
  entry,
  ui,
  writable,
  added,
  resume,
  provider,
  manageAi,
  traces,
}: {
  entry: BrowserIntegration;
  ui: IntegrationProviderUi;
  writable: boolean;
  added: boolean;
  resume: ReactNode;
  provider: ReactNode;
  manageAi: boolean;
  traces: boolean;
}) {
  const { status, app, health } = entry.summary;
  if (status === 'Uninstalled')
    return (
      <Callout
        tone="info"
        className="mb-8"
        title="Removed."
        action={writable && <SetupLink provider={entry.summary.provider}>Add again</SetupLink>}
      >
        Its linked accounts were removed. Adding it again starts over.
      </Callout>
    );
  if (status === 'Suspended')
    return <Callout tone="warning" className="mb-8" title="People get no answers until it is resumed." action={writable && resume} />;
  if (app.disabled)
    return (
      <Callout
        tone="warning"
        className="mb-8"
        title={`${app.name} is disabled.`}
        action={
          app.own && (
            <Button asChild variant="outline" className="border-current bg-transparent">
              <Link to={ui.routes.app} params={{ appId: app.appId }}>
                App settings
              </Link>
            </Button>
          )
        }
      >
        People get no answers until it is enabled.
      </Callout>
    );
  if (provider) return provider;
  const check = `Message ${app.name} in ${ui.chat} to check that it answers.`;
  if (health?.unanswered)
    return (
      <Callout
        tone="warning"
        className="mb-8"
        title="Recent questions were not answered."
        action={
          traces &&
          health.unanswered.runId && (
            <Button asChild variant="outline" className="border-current bg-transparent">
              <Link to="/settings/traces/$runId" params={{ runId: health.unanswered.runId }} search={{}}>
                View trace
              </Link>
            </Button>
          )
        }
      >
        <span className="grid gap-1">
          <span>
            Latest{' '}
            <time dateTime={health.unanswered.receivedAt} title={formatDateTime(health.unanswered.receivedAt)}>
              {ago(health.unanswered.receivedAt)}
            </time>
            : <QuestionDetail row={health.unanswered} ui={ui} manageAi={manageAi} />
          </span>
          <span>{check}</span>
        </span>
      </Callout>
    );
  if (added)
    return (
      <Callout tone="success" className="mb-8" title={`Added to ${entry.summary.externalWorkspaceName}.`}>
        {health?.awaitingFirstRequest && check}
      </Callout>
    );
  return health?.awaitingFirstRequest ? (
    <Callout tone="info" className="mb-8" title="No message has arrived yet.">
      {check}
    </Callout>
  ) : null;
}

/**
 * Why a request was replied to privately, or why its processing gave up. A failure that names the AI provider ends with a link to the AI
 * providers for someone who may manage them (`manageAi`).
 */
function QuestionDetail({ row, ui, manageAi }: { row: BrowserQuestionHealth; ui: IntegrationProviderUi; manageAi: boolean }) {
  const detail = questionDetail(row, ui);
  if (!detail) return null;
  return (
    <span>
      {detail.text}
      {detail.failure && <>. {detail.failure}</>}
      {detail.code && (
        <>
          {' '}
          <span className="font-mono text-code">{detail.code}</span>
        </>
      )}
      {detail.aiProvider && manageAi && (
        <>
          {' '}
          <Link to="/settings/ai/providers" className={cellLink}>
            AI providers
          </Link>
        </>
      )}
    </span>
  );
}

/**
 * Who asked a question and where: the member whose question started a run, over a direct message or the channel of a mention. The channel
 * reads by its name, and as a channel mention with its ID as the tooltip when Corfedo has no name for it.
 */
function QuestionOrigin({ row, ui }: { row: BrowserQuestionHealth; ui: IntegrationProviderUi }) {
  const place = row.channelName ? ui.channelName(row.channelName) : questionSourceLabels[row.source];
  // Blocks, not grid items: a truncating grid item may shrink to nothing, and the table would then give the column no width.
  return (
    <>
      {row.person && (
        <span className="block max-w-48 truncate text-foreground max-md:max-w-none" title={row.person}>
          {row.person}
        </span>
      )}
      <span
        className="block max-w-48 truncate text-muted-foreground max-md:max-w-none"
        title={row.channelName ? place : (row.channelId ?? undefined)}
      >
        {place}
      </span>
    </>
  );
}

function SelectionValue({ entry }: { entry: BrowserIntegration }) {
  const { selection } = entry;
  if (selection.mode === 'All') return <>All repositories</>;
  const hidden = selection.repositoryIds.length - selection.repositories.length;
  return (
    <span className="grid gap-1">
      <span>{selection.repositoryIds.length === 1 ? '1 repository' : `${selection.repositoryIds.length} repositories`}</span>
      {selection.repositories.length > 0 && (
        <span className="flex flex-wrap gap-x-3 gap-y-1">
          {selection.repositories.map((repository) => (
            <Link
              key={repository.repositoryId}
              to="/repositories/$repository"
              params={{ repository: repositoryParam(repository) }}
              className={cellLink}
            >
              {repository.name}
            </Link>
          ))}
        </span>
      )}
      {hidden > 0 && <span>{hidden === 1 ? 'One more you cannot see.' : `${hidden} more you cannot see.`}</span>}
    </span>
  );
}

function ProfileValue({ entry }: { entry: BrowserIntegration }) {
  const warning = profileWarning(entry.profile);
  return (
    <span className="grid gap-1">
      <span>{entry.profile ? entry.profile.name : 'None'}</span>
      {warning && (
        <span className="flex items-start gap-1.5 text-warning">
          <AlertTriangleIcon className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          <span className="text-foreground">{warning}</span>
        </span>
      )}
    </span>
  );
}

/** One change of the installation's settings: it stores the saved installation and closes the dialog with the change saved. */
function useIntegrationChange(run: () => Promise<BrowserIntegration>, onClose: SettingDialogClose) {
  const store = useStore();
  return useMutation({
    mutationFn: run,
    onSuccess: (saved) => {
      store(saved);
      onClose('saved');
    },
  });
}

/** All repositories, or the chosen ones; selected repositories the caller cannot see stay selected. */
function ChangeAccess({ entry, onClose }: { entry: BrowserIntegration; onClose: SettingDialogClose }) {
  const scope = useSecurityScope();
  const write = useWriteAction('IntegrationsWrite');
  const visible = entry.selection.repositories.map((x) => ({ id: x.repositoryId, name: x.name }));
  const hidden = entry.selection.repositoryIds.filter((x) => !visible.some((v) => v.id === x));
  const [mode, setMode] = useState(entry.selection.mode);
  const [chosen, setChosen] = useState<Choice[]>(visible);
  const ids = mode === 'All' ? [] : [...chosen.map((x) => x.id), ...hidden];
  const changed =
    mode !== entry.selection.mode ||
    ids.length !== entry.selection.repositoryIds.length ||
    ids.some((x) => !entry.selection.repositoryIds.includes(x));
  const save = useIntegrationChange(() => change(scope, entry, { selectionMode: mode, repositoryIds: ids }), onClose);
  return (
    <SettingDialog
      title="Repositories"
      wide
      action="Save"
      write={write}
      ready={changed && (mode === 'All' || ids.length > 0)}
      pending={save.isPending}
      error={save.error}
      errorTitle="The repositories were not saved"
      onSubmit={() => save.mutate()}
      onClose={onClose}
      description="Answers read only these repositories. After you remove one, follow-up questions in existing threads start without the earlier context."
    >
      <RepositoryChoice mode={mode} onMode={setMode} chosen={chosen} onChosen={setChosen} kept={hidden.length} />
    </SettingDialog>
  );
}

function ChangeProfile({ entry, onClose }: { entry: BrowserIntegration; onClose: SettingDialogClose }) {
  const scope = useSecurityScope();
  const write = useWriteAction('IntegrationsWrite');
  const id = useId();
  const profiles = useQuery(profilesQuery(scope));
  const [profileId, setProfileId] = useState(entry.profile && !entry.profile.deleted ? entry.profile.profileId : '');
  const save = useIntegrationChange(() => change(scope, entry, { profileId: profileId || null }), onClose);
  return (
    <SettingDialog
      title="Profile"
      action="Save"
      write={write}
      ready={profileId !== (entry.profile?.profileId ?? '')}
      pending={save.isPending}
      error={save.error}
      errorTitle="The profile was not saved"
      onSubmit={() => save.mutate()}
      onClose={onClose}
      description="Answers use this profile’s model, tools and instructions. Only people who may use it get answers."
    >
      {profiles.isError ? (
        <Failure className="my-0" error={profiles.error} retry={() => void profiles.refetch()} />
      ) : !profiles.data ? (
        <Loading>Loading profiles…</Loading>
      ) : (
        <Field id={`${id}-profile`} label="Profile">
          <NativeSelect id={`${id}-profile`} value={profileId} onChange={(event) => setProfileId(event.target.value)}>
            <NativeSelectOption value="">None</NativeSelectOption>
            {profiles.data.profiles.map((profile) => (
              <NativeSelectOption key={profile.profileId} value={profile.profileId}>
                {profile.name}
              </NativeSelectOption>
            ))}
          </NativeSelect>
        </Field>
      )}
    </SettingDialog>
  );
}

function ChannelsValue({ entry, ui }: { entry: BrowserIntegration; ui: IntegrationProviderUi }) {
  const text = channelModeText(entry.channelMode);
  if (entry.channelMode !== 'Selected') return <>{text}</>;
  return (
    <span className="grid gap-1">
      <span>{text}</span>
      {entry.channels.length === 0 ? (
        <span className="flex items-start gap-1.5 text-warning">
          <AlertTriangleIcon className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          <span className="text-foreground">No channel is selected, so no mention is answered.</span>
        </span>
      ) : (
        <span className="flex flex-wrap gap-x-3 gap-y-1 text-foreground">
          {entry.channels.map((channel) => (
            <span key={channel.id}>{ui.channelName(channel.name)}</span>
          ))}
        </span>
      )}
    </span>
  );
}

/** Channels by name from the list read once from the provider, a page at a time. */
function channelSource(key: readonly unknown[], channels: readonly BrowserWorkspaceChannel[], ui: IntegrationProviderUi): ChoiceSource {
  const pageSize = 50;
  return {
    key,
    placeholder: 'Search channels',
    empty: (q) => noChannels(ui, q),
    load: async (q, cursor) => {
      const matches = matchChannels(channels, q),
        start = Number(cursor ?? 0);
      return {
        choices: matches
          .slice(start, start + pageSize)
          .map((channel) => ({ id: channel.id, name: ui.channelName(channel.name), detail: channel.private ? 'Private' : undefined })),
        nextCursor: start + pageSize < matches.length ? String(start + pageSize) : null,
      };
    },
  };
}

/**
 * No channels, the chosen ones or every channel the app is in. The channels are picked under their option, and the selection is kept when
 * another one is chosen.
 */
function ChangeChannels({ entry, ui, onClose }: { entry: BrowserIntegration; ui: IntegrationProviderUi; onClose: SettingDialogClose }) {
  const scope = useSecurityScope();
  const write = useWriteAction('IntegrationsWrite');
  const [mode, setMode] = useState(entry.channelMode);
  const listed = useQuery({ ...integrationChannelsQuery(scope, entry.summary.installationId), enabled: mode === 'Selected' });
  const [chosen, setChosen] = useState<Choice[]>(entry.channels.map((channel) => ({ id: channel.id, name: ui.channelName(channel.name) })));
  // Saving refreshes the names of listed channels; a channel the provider no longer lists keeps its stored name.
  const stored = new Map(entry.channels.map((channel) => [channel.id, channel.name]));
  const current = new Map(listed.data?.channels.map((channel) => [channel.id, channel.name]));
  const channels = chosen.map((choice) => ({ id: choice.id, name: current.get(choice.id) ?? stored.get(choice.id) ?? choice.name }));
  const outside = listed.data?.channels.filter((channel) => !channel.member && chosen.some((choice) => choice.id === channel.id)) ?? [];
  const changed =
    mode !== entry.channelMode ||
    channels.length !== entry.channels.length ||
    channels.some((channel) => !entry.channels.some((x) => x.id === channel.id && x.name === channel.name));
  const save = useIntegrationChange(() => change(scope, entry, { channelMode: mode, channels }), onClose);
  return (
    <SettingDialog
      title="Answers in"
      wide
      action="Save"
      write={write}
      ready={changed && !(mode === 'Selected' && channels.length === 0)}
      pending={save.isPending}
      error={save.error}
      errorTitle="The channels were not saved"
      onSubmit={() => save.mutate()}
      onClose={onClose}
      description="Everyone in a channel sees the answers there, written with the access of the person who asked. In a shared channel that includes people from other organizations."
    >
      <p>Corfedo always answers direct messages. In channels it answers when someone mentions it.</p>
      <RadioOptions
        label="Channels"
        value={mode}
        onValueChange={setMode}
        options={channelOptions(ui).map((option) =>
          option.value !== 'Selected'
            ? option
            : {
                ...option,
                content: listed.isError ? (
                  <Failure
                    className="my-0"
                    error={listed.error}
                    title={`${ui.name} did not list the channels`}
                    retry={() => void listed.refetch()}
                  />
                ) : !listed.data ? (
                  <Loading>Loading channels from {ui.name}…</Loading>
                ) : (
                  <>
                    <MultiSelect
                      label="Channels"
                      source={channelSource(
                        [...integrationKeys.channels(scope, entry.summary.installationId), 'choices'],
                        listed.data.channels,
                        ui,
                      )}
                      value={chosen}
                      onChange={setChosen}
                      limit={maximumChannels}
                    />
                    {listed.data.truncated && <p className="text-muted-foreground">There are more channels than are listed here.</p>}
                    {outside.length > 0 && (
                      <p className="flex items-start gap-1.5">
                        <AlertTriangleIcon className="mt-0.5 size-4 shrink-0 text-warning" aria-hidden="true" />
                        <span>
                          The app is not in {outside.map((channel) => ui.channelName(channel.name)).join(', ')}. {ui.addToChannel}
                        </span>
                      </p>
                    )}
                  </>
                ),
              },
        )}
      />
    </SettingDialog>
  );
}

function Remove({ entry, ui, onClose }: { entry: BrowserIntegration; ui: IntegrationProviderUi; onClose: () => void }) {
  const write = useWriteAction('IntegrationsWrite');
  const store = useStore();
  const scope = useSecurityScope();
  const id = useId();
  const [typed, setTyped] = useState('');
  const name = entry.summary.externalWorkspaceName;
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserUninstallIntegration({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { installationId: entry.summary.installationId },
            body: { expectedRevision: entry.summary.revision },
          }),
        ),
      ),
    onSuccess: (saved) => {
      store(saved);
      onClose();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Remove ${name}?`}
      description={<p>{removeConsequence(Number(entry.linkedAccountCount), ui.workspace, name)}</p>}
      action="Remove"
      pendingAction="Removing…"
      destructive
      pending={remove.isPending}
      ready={typed === name}
      error={remove.error ?? undefined}
      errorTitle="The integration was not removed"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    >
      <div className="grid gap-1.5">
        <Label htmlFor={id}>
          Type <span className="font-mono">{name}</span> to confirm
        </Label>
        <Input
          id={id}
          value={typed}
          onChange={(event) => setTyped(event.target.value)}
          autoComplete="off"
          spellCheck={false}
          disabled={remove.isPending}
        />
      </div>
    </ConfirmDialog>
  );
}

function LinkedAccounts({
  entry,
  ui,
  writable,
  onRemove,
}: {
  entry: BrowserIntegration;
  ui: IntegrationProviderUi;
  writable: boolean;
  onRemove: (link: BrowserIntegrationLink) => void;
}) {
  const scope = useSecurityScope();
  const pages = useSectionPages(null);
  const links = useQuery({
    ...integrationLinksQuery(scope, entry.summary.installationId, pages.cursor),
    placeholderData: keepPreviousData,
  });
  const count = Number(entry.linkedAccountCount);
  return (
    <Section
      title="Linked accounts"
      description={count === 0 ? undefined : count === 1 ? `1 ${ui.account} is linked.` : `${count} ${ui.account}s are linked.`}
    >
      <DataTable
        caption="Linked accounts"
        rows={links.data?.links}
        rowKey={(link) => link.linkId}
        empty={`No ${ui.account} is linked yet. People link theirs the first time they ask.`}
        pending={
          links.isError ? <Failure error={links.error} retry={() => void links.refetch()} /> : <Loading>Loading linked accounts…</Loading>
        }
        columns={[
          {
            header: ui.account,
            primary: true,
            wrap: true,
            cell: (link) => <span className="font-medium">{link.externalDisplayName}</span>,
          },
          {
            header: 'Corfedo member',
            wrap: true,
            cell: (link) => (
              <Link to="/settings/members/$actorId" params={{ actorId: link.actorId }} className={cellLink}>
                {link.actorName ?? 'Unnamed account'}
              </Link>
            ),
          },
          { header: 'Linked', type: 'date', cell: (link) => formatDate(link.linkedAt) },
          {
            header: 'Actions',
            type: 'actions',
            cell: (link) =>
              writable && (
                <Button
                  variant="ghost"
                  size="sm"
                  aria-label={`Remove the link of ${link.externalDisplayName}`}
                  onClick={() => onRemove(link)}
                >
                  Remove
                </Button>
              ),
          },
        ]}
        footer={<Pager next={links.data?.nextCursor ? () => pages.next(links.data.nextCursor!) : undefined} previous={pages.previous} />}
      />
    </Section>
  );
}

function RemoveLink({
  entry,
  ui,
  link,
  onClose,
}: {
  entry: BrowserIntegration;
  ui: IntegrationProviderUi;
  link: BrowserIntegrationLink;
  onClose: () => void;
}) {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserRemoveIntegrationLink({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { installationId: entry.summary.installationId, linkId: link.linkId },
          }),
        ),
      ),
    onSuccess: () => {
      refreshIntegrations(scope);
      onClose();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Remove the link of ${link.externalDisplayName}?`}
      action="Remove"
      pendingAction="Removing…"
      destructive
      description={<p>Their next question in {ui.chat} asks them to link their account again. Answers in progress finish.</p>}
      pending={remove.isPending}
      error={remove.error ?? undefined}
      errorTitle="The link was not removed"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}

/**
 * The provider's own health rows, when the integration last received anything, and its questions of the last 30 days with what became of each;
 * no message content. A question with a run links to its trace for someone who sees every run's trace. The age shows beside the heading
 * once the data is older than its refresh interval, and a failed refresh keeps the last data.
 */
function Activity({ entry, ui }: { entry: BrowserIntegration; ui: IntegrationProviderUi }) {
  const scope = useSecurityScope();
  const health = useQuery(deliveryHealthQuery(scope, entry.summary.installationId));
  const traces = runScopes(useQuery(traceLevelsQuery(scope)).data?.access).all;
  const manageAi = useQuery(tenantQuery(scope)).data?.permissions.includes('AiManage') ?? false;
  const stale = health.dataUpdatedAt > 0 && Date.now() - health.dataUpdatedAt > deliveryHealthInterval;
  const updated = stale || (health.isError && health.data) ? `Updated ${ago(new Date(health.dataUpdatedAt).toISOString())}.` : undefined;
  const lastEvent = health.data?.lastEventAt;
  const [shown, setShown] = useState<'all' | 'unanswered'>('all');
  const questions = (health.data?.questions ?? []).filter((row) => shown === 'all' || unansweredQuestion(row));
  return (
    <Section
      title="Activity"
      description="Check that questions arrive and get answered."
      actions={updated && <span className="text-muted-foreground">{updated}</span>}
    >
      {!health.data ? (
        health.isError ? (
          <Failure error={health.error} retry={() => void health.refetch()} />
        ) : (
          <Loading>Loading activity…</Loading>
        )
      ) : (
        <div className="grid gap-6">
          {health.isError && (
            <Failure className="my-0" error={health.error} title="Activity could not be refreshed" retry={() => void health.refetch()} />
          )}
          <SettingRows>
            {ui.HealthRows && <ui.HealthRows health={health.data} />}
            <SettingRow
              name="Last message"
              value={
                lastEvent ? (
                  <time dateTime={lastEvent} title={formatDateTime(lastEvent)}>
                    {ago(lastEvent)}
                  </time>
                ) : (
                  noMessages(entry.summary, ui.chat)
                )
              }
            />
          </SettingRows>
          <div className="grid gap-2">
            <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
              <h3 className="font-medium">Questions in the last 30 days</h3>
              {health.data.questions.some(unansweredQuestion) && (
                <SegmentedControl
                  label="Questions shown"
                  value={shown}
                  onValueChange={setShown}
                  options={[
                    { value: 'all', label: 'All' },
                    { value: 'unanswered', label: 'Not answered' },
                  ]}
                />
              )}
            </div>
            {health.data.questions.length >= maximumQuestions && (
              <p className="text-muted-foreground">Showing the latest {maximumQuestions}.</p>
            )}
            <DataTable
              caption="Questions in the last 30 days"
              rows={questions}
              rowKey={(row) => row.inboundId}
              empty="No questions yet."
              columns={[
                { header: 'Received', type: 'date', primary: true, cell: (row) => formatDateTime(row.receivedAt) },
                { header: 'From', cell: (row) => <QuestionOrigin row={row} ui={ui} /> },
                { header: 'Status', cell: (row) => <StateBadge state={questionStatus(row)} /> },
                { header: 'Details', wrap: true, cell: (row) => <QuestionDetail row={row} ui={ui} manageAi={manageAi} /> },
                ...(traces
                  ? [
                      {
                        header: 'Trace',
                        type: 'actions',
                        cell: (row) =>
                          row.runId && (
                            <Link to="/settings/traces/$runId" params={{ runId: row.runId }} search={{}} className={cellLink}>
                              View trace
                            </Link>
                          ),
                      } satisfies Column<BrowserQuestionHealth>,
                    ]
                  : []),
              ]}
            />
          </div>
        </div>
      )}
    </Section>
  );
}
