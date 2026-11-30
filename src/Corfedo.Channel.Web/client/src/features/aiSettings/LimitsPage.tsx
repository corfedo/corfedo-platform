import { useId, useState } from 'react';
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { PlusIcon } from 'lucide-react';
import { browserSetAiActorLimit, browserSetAiLimits, type BrowserAiActorLimit, type BrowserAiLimits } from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { Callout, Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { Pager, useSectionPages } from '../../components/corfedo/Pager';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable } from '../../components/corfedo/DataTable';
import { useDialog } from '../../components/corfedo/dialogs';
import { DialogSetting, SettingDialog, SettingRows, type SettingDialogClose } from '../../components/corfedo/SettingRows';
import { formatDate } from '../../lib/time';
import { SingleSelect, type Choice, useDirectorySource } from '../access/Selection';
import { Field } from '../connect/ApiKeyForm';
import { amountFormat, formatMoney, formatSpend, parseAmount, unpricedModels } from './model';
import { refreshAiSettings, limitsQuery, managedProfilesQuery, overridesQuery, providersQuery } from './queries';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';

type Panel = { kind: 'add' } | { kind: 'override'; actor: BrowserAiActorLimit } | { kind: 'remove'; actor: BrowserAiActorLimit };

const limitText = (limit?: number | string | null) =>
  limit === undefined || limit === null ? 'No limit' : `${formatMoney(limit)} a month`;

/** `/settings/ai/limits`: monthly spending limits of the workspace and its members, with this month's spend. */
export function LimitsPage() {
  const scope = useSecurityScope();
  const limits = useQuery(limitsQuery(scope));
  const pages = useSectionPages(null);
  const overrides = useQuery({ ...overridesQuery(scope, pages.cursor), placeholderData: keepPreviousData });
  const profiles = useQuery(managedProfilesQuery(scope));
  const providers = useQuery(providersQuery(scope));
  const dialog = useDialog<Panel>();
  const { shown: panel, close } = dialog;
  const title = (
    <PageTitle title="Spending limits">
      How much AI answers may cost each month, for the workspace and each member. Answers stop once a limit is reached, until the month ends
      (UTC).
    </PageTitle>
  );
  if (limits.isPending)
    return (
      <>
        {title}
        <Loading>Loading spending limits…</Loading>
      </>
    );
  if (limits.isError)
    return (
      <>
        {title}
        <Failure error={limits.error} retry={() => void limits.refetch()} />
      </>
    );
  const data = limits.data;
  const unpriced = profiles.data && providers.data ? unpricedModels(profiles.data.profiles, providers.data.providers) : [];
  const rows = overrides.data?.overrides;
  return (
    <>
      {title}
      {unpriced.length > 0 && (
        <Callout tone="warning" alert className="mb-4">
          Limits need a price for every model profiles use. Without a price:{' '}
          {unpriced.map((item) => `${item.model} (${item.profile})`).join(', ')}.{' '}
          <Link to="/settings/ai/providers" className="link">
            Set prices on the provider
          </Link>
          .
        </Callout>
      )}
      <Section title="This month">
        <SettingRows>
          <DialogSetting
            name="Workspace limit"
            label="Change workspace limit"
            writable
            value={
              <span className="tabular">
                {formatSpend(data.tenantSpend)} spent of {limitText(data.tenantMonthlyLimit).toLowerCase()} · resets{' '}
                {formatDate(data.resetsAt)}
              </span>
            }
            dialog={(close) => <LimitDialog limits={data} target="tenant" onClose={close} />}
          />
          <DialogSetting
            name="Limit for each member"
            label="Change limit for each member"
            writable
            value={`${limitText(data.actorMonthlyLimit)}, unless a member has their own limit below.`}
            dialog={(close) => <LimitDialog limits={data} target="member" onClose={close} />}
          />
        </SettingRows>
      </Section>
      <Section
        title="Members with their own limit"
        description="A member’s own limit replaces the limit for each member, higher or lower."
        actions={
          <Button variant="outline" size="sm" onClick={() => dialog.open({ kind: 'add' })}>
            <PlusIcon aria-hidden="true" />
            Add limit
          </Button>
        }
      >
        <DataTable
          caption="Members with their own limit"
          rows={rows}
          rowKey={(row) => row.actorId}
          empty="No member has their own limit."
          pending={
            overrides.isError ? (
              <Failure error={overrides.error} retry={() => void overrides.refetch()} />
            ) : (
              <Loading>Loading limits…</Loading>
            )
          }
          columns={[
            {
              header: 'Member',
              primary: true,
              wrap: true,
              cell: (row) => <span className="font-medium">{row.displayName ?? 'Unnamed account'}</span>,
            },
            { header: 'Kind', muted: true, cell: (row) => (row.serviceAccount ? 'Service account' : 'Member') },
            { header: 'Monthly limit', type: 'number', cell: (row) => formatMoney(row.monthlyLimit) },
            {
              header: 'Actions',
              type: 'actions',
              cell: (row) => (
                <span className="inline-flex gap-1">
                  <Button
                    variant="ghost"
                    size="sm"
                    aria-label={`Change limit of ${row.displayName ?? 'Unnamed account'}`}
                    onClick={() => dialog.open({ kind: 'override', actor: row })}
                  >
                    Change
                  </Button>
                  <Button
                    variant="ghost"
                    size="sm"
                    aria-label={`Remove limit of ${row.displayName ?? 'Unnamed account'}`}
                    onClick={() => dialog.open({ kind: 'remove', actor: row })}
                  >
                    Remove
                  </Button>
                </span>
              ),
            },
          ]}
          footer={
            <Pager next={overrides.data?.nextCursor ? () => pages.next(overrides.data.nextCursor!) : undefined} previous={pages.previous} />
          }
        />
      </Section>
      {panel?.kind === 'add' && <OverrideDialog onClose={close} />}
      {panel?.kind === 'override' && <OverrideDialog actor={panel.actor} onClose={close} />}
      {panel?.kind === 'remove' && <RemoveOverride actor={panel.actor} onClose={close} />}
    </>
  );
}

function LimitDialog({ limits, target, onClose }: { limits: BrowserAiLimits; target: 'tenant' | 'member'; onClose: SettingDialogClose }) {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const id = useId();
  const current = target === 'tenant' ? limits.tenantMonthlyLimit : limits.actorMonthlyLimit;
  const [text, setText] = useState(current === undefined || current === null ? '' : String(current));
  const [attempted, setAttempted] = useState(false);
  const amount = parseAmount(text);
  const save = useMutation({
    mutationFn: (value: number | null) =>
      scope.run((signal) =>
        responseData(
          browserSetAiLimits({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: {
              tenantMonthlyLimit: target === 'tenant' ? value : limits.tenantMonthlyLimit,
              actorMonthlyLimit: target === 'member' ? value : limits.actorMonthlyLimit,
              expectedRevision: limits.revision,
            },
          }),
        ),
      ),
    onSuccess: () => {
      refreshAiSettings(scope);
      onClose('saved');
    },
    onError: () => refreshAiSettings(scope),
  });
  const submit = () => {
    setAttempted(true);
    if (amount !== undefined) save.mutate(amount);
  };
  return (
    <SettingDialog
      title={target === 'tenant' ? 'Workspace limit' : 'Limit for each member'}
      action="Save"
      write={write}
      pending={save.isPending}
      error={save.error}
      errorTitle="The limit was not saved"
      onSubmit={submit}
      onClose={onClose}
      description={
        <>
          {target === 'tenant'
            ? 'Every answer in the workspace stops once this month’s spend reaches it.'
            : 'Applies to every member and service account without their own limit.'}{' '}
          Leave it empty for no limit.
        </>
      }
    >
      <Field
        id={`${id}-amount`}
        label="Monthly limit ($)"
        error={attempted && amount === undefined ? `${amountFormat} Leave it empty for no limit.` : undefined}
      >
        <Input
          id={`${id}-amount`}
          inputMode="decimal"
          value={text}
          onChange={(event) => setText(event.target.value)}
          className="tabular"
          autoComplete="off"
        />
      </Field>
    </SettingDialog>
  );
}

function useOverride(onSaved: () => void) {
  const scope = useSecurityScope();
  return useMutation({
    mutationFn: ({ actorId, limit }: { actorId: string; limit: number | null }) =>
      scope.run((signal) =>
        responseData(
          browserSetAiActorLimit({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { actorId },
            body: { monthlyLimit: limit },
          }),
        ),
      ),
    onSuccess: () => {
      refreshAiSettings(scope);
      onSaved();
    },
  });
}

function OverrideDialog({ actor, onClose }: { actor?: BrowserAiActorLimit; onClose: () => void }) {
  const write = useWriteAction();
  const id = useId();
  const members = useDirectorySource(['User', 'ServiceAccount']);
  const [picked, setPicked] = useState<Choice | undefined>(actor && { id: actor.actorId, name: actor.displayName ?? 'Unnamed account' });
  const [text, setText] = useState(actor ? String(actor.monthlyLimit) : '');
  const [attempted, setAttempted] = useState(false);
  const amount = parseAmount(text);
  const save = useOverride(onClose);
  const submit = () => {
    setAttempted(true);
    if (picked && typeof amount === 'number') save.mutate({ actorId: picked.id, limit: amount });
  };
  return (
    <SettingDialog
      title={actor ? `Limit of ${picked?.name}` : 'Add limit'}
      description="Replaces the limit for each member, higher or lower."
      wide
      action="Save"
      write={write}
      pending={save.isPending}
      error={save.error}
      errorTitle="The limit was not saved"
      onSubmit={submit}
      onClose={onClose}
    >
      {!actor && <SingleSelect label="Member" source={members} value={picked} onChange={setPicked} />}
      {attempted && !picked && (
        <p role="alert" className="text-danger">
          Choose a member.
        </p>
      )}
      <Field id={`${id}-amount`} label="Monthly limit ($)" error={attempted && typeof amount !== 'number' ? amountFormat : undefined}>
        <Input
          id={`${id}-amount`}
          inputMode="decimal"
          value={text}
          onChange={(event) => setText(event.target.value)}
          className="tabular"
          autoComplete="off"
        />
      </Field>
    </SettingDialog>
  );
}

function RemoveOverride({ actor, onClose }: { actor: BrowserAiActorLimit; onClose: () => void }) {
  const write = useWriteAction();
  const save = useOverride(onClose);
  return (
    <ConfirmDialog
      write={write}
      title={`Remove the limit of ${actor.displayName ?? 'Unnamed account'}?`}
      action="Remove limit"
      pendingAction="Removing…"
      description={<p>The limit for each member applies to them again.</p>}
      pending={save.isPending}
      error={save.error ?? undefined}
      errorTitle="The limit was not removed"
      onConfirm={() => save.mutate({ actorId: actor.actorId, limit: null })}
      onClose={onClose}
    />
  );
}
