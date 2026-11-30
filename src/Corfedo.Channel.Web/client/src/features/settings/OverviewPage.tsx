import { forwardRef, type AnchorHTMLAttributes, type ReactNode } from 'react';
import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { createLink, Link } from '@tanstack/react-router';
import {
  AlertTriangleIcon,
  BlocksIcon,
  BookIcon,
  BotIcon,
  CableIcon,
  CheckCircle2Icon,
  ChevronRightIcon,
  CircleDashedIcon,
  CircleDotIcon,
  CircleIcon,
  ClockIcon,
  KeySquareIcon,
  LogInIcon,
  UsersIcon,
  type LucideIcon,
} from 'lucide-react';
import { useSecurityScope } from '../../app/context';
import { Failure, Loading, PageTitle } from '../../components/Primitives';
import { BrandMark } from '../../components/corfedo/brand/BrandMark';
import type { MarkName } from '../../components/corfedo/brand/marks';
import { formatDateTime } from '../../lib/time';
import { aiCondition, formatMoney, formatSpend } from '../aiSettings/model';
import { limitsQuery, managedProfilesQuery, providersQuery } from '../aiSettings/queries';
import { tenantQuery } from '../access/queries';
import { providerMarks } from '../integrations/providers/names';
import { integrationsQuery } from '../integrations/queries';
import { actionLabel, performer, target } from '../audit/model';
import { recentChangesQuery } from '../audit/queries';
import { hasClientConnectionQuery } from '../connect/queries';
import { summaryQuery } from '../repositories/data/queries';
import { runScopes } from '../runs/model';
import { traceLevelsQuery } from '../runs/queries';
import { signInConnectionsQuery } from '../signin/queries';
import { sourceOptions } from '../sources/options';
import { connectionsQuery } from '../sources/queries';
import { signInMarks } from '../setup/templates';
import { catalogueMarks } from './clientAccess';
import {
  attentionItems,
  clientAccessCondition,
  integrationsCondition,
  repositoriesCondition,
  setupSteps,
  signInCondition,
  sourcesCondition,
  statusCount,
  unfinishedItems,
  type AttentionItem,
  type Condition,
  type SetupStep,
} from './overview';
import { clientPolicyQuery } from './queries';
import { settingsGroups } from './sections';
import { cn } from '@/lib/utils';

/**
 * `/settings`: setup progress while required steps remain, operational problems, unfinished changes, one tile per area the actor manages
 * in a fixed order, and the latest audit entries. It has no forms; values are changed in their sections.
 */
export function OverviewPage() {
  const scope = useSecurityScope();
  const tenant = useQuery(tenantQuery(scope));
  const traceLevels = useQuery(traceLevelsQuery(scope));
  const permissions = tenant.data?.permissions ?? [];
  const may = (permission: string) => permissions.includes(permission);
  const sources = useQuery({ ...connectionsQuery(scope), enabled: may('SourcesRead') });
  const repositories = useQuery({ ...summaryQuery(scope), enabled: may('SourcesRead') });
  const signIn = useQuery({ ...signInConnectionsQuery(scope), enabled: may('SignInRead') });
  const policy = useQuery({ ...clientPolicyQuery(scope), enabled: may('ClientApplicationsRead') });
  const providers = useQuery({ ...providersQuery(scope), enabled: may('AiManage') });
  const profiles = useQuery({ ...managedProfilesQuery(scope), enabled: may('AiManage') });
  const limits = useQuery({ ...limitsQuery(scope), enabled: may('AiManage') });
  const connected = useQuery({ ...hasClientConnectionQuery(scope), enabled: may('SourcesWrite') });
  const integrations = useQuery({ ...integrationsQuery(scope), enabled: may('IntegrationsRead') });
  const audit = useQuery({ ...recentChangesQuery(scope), enabled: may('AuditRead') });
  const name = tenant.data?.name ?? 'this workspace';
  const header = <PageTitle title="Settings">How {name} is set up, and what needs you.</PageTitle>;
  if (traceLevels.isError)
    return (
      <>
        {header}
        <Failure error={traceLevels.error} retry={() => void traceLevels.refetch()} />
      </>
    );
  if (!tenant.data || traceLevels.isPending)
    return (
      <>
        {header}
        <Loading>Loading settings…</Loading>
      </>
    );
  if (settingsGroups(permissions, runScopes(traceLevels.data?.access).all).length === 0)
    return (
      <>
        {header}
        <p className="text-muted-foreground">You don’t manage any settings in this workspace.</p>
      </>
    );
  // Setup waits for client access, which decides whether Connect an agent is a step, so the list does not change after it appears.
  const steps =
    may('SourcesWrite') &&
    sources.data &&
    repositories.data &&
    connected.data !== undefined &&
    (!may('ClientApplicationsRead') || !policy.isPending)
      ? setupSteps({
          sources: sources.data,
          repositories: repositories.data,
          clientConnected: connected.data,
          mcpEnabled: policy.data && policy.data.mcpAccess !== 'Off',
          providers: providers.data?.providers,
          profiles: profiles.data?.profiles,
          signIn: signIn.data?.connections,
        })
      : undefined;
  const attention = attentionItems({
    providers: providers.data?.providers,
    sources: sources.data,
    integrations: integrations.data?.installations,
    repositories: repositories.data,
  });
  const unfinished = unfinishedItems(signIn.data?.connections);
  const forgeMarks = [
    ...new Set(
      (sources.data ?? []).flatMap((connection) => {
        const option = sourceOptions.find((item) => item.provider === connection.provider);
        return option && 'mark' in option ? [option.mark as MarkName] : [];
      }),
    ),
  ];
  const signInConnectionMarks = [
    ...new Set((signIn.data?.connections ?? []).flatMap((connection) => signInMarks[connection.template] ?? [])),
  ];
  const integrationMarks = [...new Set((integrations.data?.installations ?? []).map((integration) => providerMarks[integration.provider]))];
  const clientMarks =
    policy.data && policy.data.mcpAccess !== 'Off' && policy.data.mcpClients === 'Selected'
      ? policy.data.selectedMcpClients.map((entry) => catalogueMarks[entry]).filter(Boolean)
      : [];
  const spend = limits.data && Number(limits.data.tenantSpend);
  const limit = limits.data?.tenantMonthlyLimit != null ? Number(limits.data.tenantMonthlyLimit) : undefined;
  return (
    <>
      {header}
      <div className="grid gap-8">
        {steps && steps.some((step) => !step.optional && step.status !== 'done') && (
          <Setup name={name} steps={steps} firstSource={sources.data?.[0]?.forgeConnectionId} />
        )}
        {(attention.length > 0 || unfinished.length > 0) && (
          <div className="grid gap-6">
            {attention.length > 0 && (
              <Rows title="Needs attention">
                {attention.map((item) => (
                  <AttentionRow key={item.key} item={item} />
                ))}
              </Rows>
            )}
            {unfinished.length > 0 && (
              <Rows title="Unfinished changes">
                {unfinished.map((item) => (
                  <li key={item.connectionId}>
                    <RowAnchor
                      to="/settings/sign-in/$connectionId"
                      params={{ connectionId: item.connectionId }}
                      icon={ClockIcon}
                      title={item.title}
                      detail={item.detail}
                      label="Continue"
                    />
                  </li>
                ))}
              </Rows>
            )}
          </div>
        )}
        <section aria-labelledby="overview-workspace" className="@container">
          <h2 id="overview-workspace" className="mb-3 text-base font-semibold">
            Workspace
          </h2>
          <ul className="grid gap-3 @min-[40rem]:grid-cols-2 @min-[60rem]:grid-cols-3">
            {may('SignInRead') && (
              <li className="grid">
                <Tile
                  to="/settings/sign-in"
                  icon={LogInIcon}
                  title="Sign-in"
                  condition={state(signIn, (data) => signInCondition(data.connections))}
                  footer={<Marks marks={signInConnectionMarks} />}
                />
              </li>
            )}
            {may('MembersRead') && (
              <li className="grid">
                <Tile
                  to="/settings/members"
                  icon={UsersIcon}
                  title="Members and groups"
                  condition={{ summary: 'People and service accounts', detail: 'Roles, groups, suspension and removal' }}
                />
              </li>
            )}
            {may('SourcesRead') && (
              <li className="grid">
                <Tile
                  to="/settings/sources"
                  icon={CableIcon}
                  title="Sources"
                  condition={state(sources, sourcesCondition)}
                  footer={<Marks marks={forgeMarks} />}
                />
              </li>
            )}
            {may('SourcesRead') && (
              <li className="grid">
                <Tile
                  to="/settings/repositories"
                  icon={BookIcon}
                  title="Repositories"
                  condition={state(repositories, repositoriesCondition)}
                  footer={
                    repositories.data &&
                    Number(repositories.data.total) > 0 && (
                      <Bar value={statusCount(repositories.data, 'Searchable')} total={Number(repositories.data.total)} tone="success" />
                    )
                  }
                />
              </li>
            )}
            {may('AiManage') && (
              <li className="grid">
                <Tile
                  to={providers.data?.providers.length ? '/settings/ai/profiles' : '/settings/ai/providers'}
                  icon={BotIcon}
                  title="AI"
                  condition={
                    providers.data && profiles.data
                      ? aiCondition(providers.data.providers, profiles.data.profiles)
                      : providers.isError || profiles.isError
                        ? 'error'
                        : 'pending'
                  }
                  footer={
                    providers.data?.providers.length && spend !== undefined ? (
                      <span className="grid gap-1.5">
                        <span className="flex justify-between gap-3 text-muted-foreground">
                          <span>Spent this month</span>
                          <span className="text-foreground tabular">
                            {formatSpend(spend)}
                            {limit !== undefined ? ` of ${formatMoney(limit)}` : ''}
                          </span>
                        </span>
                        {limit !== undefined && limit > 0 && <Bar value={spend} total={limit} tone="primary" />}
                      </span>
                    ) : undefined
                  }
                />
              </li>
            )}
            {may('IntegrationsRead') && (
              <li className="grid">
                <Tile
                  to="/settings/integrations"
                  icon={BlocksIcon}
                  title="Integrations"
                  condition={state(integrations, (data) => integrationsCondition(data.installations))}
                  footer={<Marks marks={integrationMarks} />}
                />
              </li>
            )}
            {may('ClientApplicationsRead') && (
              <li className="grid">
                <Tile
                  to="/settings/client-access"
                  icon={KeySquareIcon}
                  title="Client access"
                  condition={state(policy, clientAccessCondition)}
                  footer={<Marks marks={clientMarks} />}
                />
              </li>
            )}
          </ul>
        </section>
        {may('AuditRead') && (
          <section aria-labelledby="overview-recent">
            <div className="mb-3 flex items-center justify-between gap-3">
              <h2 id="overview-recent" className="text-base font-semibold">
                Recent changes
              </h2>
              <Link to="/settings/audit" className="link">
                Audit log
              </Link>
            </div>
            {audit.isPending ? (
              <Loading>Loading changes…</Loading>
            ) : audit.isError ? (
              <p className="text-muted-foreground">Recent changes could not be loaded.</p>
            ) : audit.data.events.length === 0 ? (
              <p className="text-muted-foreground">No changes yet.</p>
            ) : (
              <ul className="surface-group divide-y divide-hairline">
                {audit.data.events.map((event) => {
                  const who = performer(event),
                    what = target(event);
                  return (
                    <li key={event.auditEventId} className="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-0.5 px-4 py-2.5">
                      <span className="min-w-0">
                        <span className="font-medium">{who.name}</span>
                        {who.detail && <span className="text-muted-foreground"> {who.detail}</span>}
                        <span className="text-muted-foreground"> · </span>
                        {actionLabel(event.action)}
                        <span className="text-muted-foreground"> · </span>
                        {what.name}
                      </span>
                      <time dateTime={event.createdAt} className="text-muted-foreground tabular">
                        {formatDateTime(event.createdAt)}
                      </time>
                    </li>
                  );
                })}
              </ul>
            )}
          </section>
        )}
      </div>
    </>
  );
}

function state<T>(query: UseQueryResult<T>, condition: (data: T) => Condition): Condition | 'pending' | 'error' {
  return query.data !== undefined ? condition(query.data) : query.isError ? 'error' : 'pending';
}

const stepIcons: Record<SetupStep['status'], { icon: LucideIcon; className: string; label: string }> = {
  done: { icon: CheckCircle2Icon, className: 'text-success', label: 'Done' },
  progress: { icon: ClockIcon, className: 'text-primary-accent', label: 'In progress' },
  todo: { icon: CircleIcon, className: 'text-muted-foreground', label: 'To do' },
};

/** Set up {workspace}: progress over the required steps and every step as a row that links to where it is done or managed; the next required step is marked. */
function Setup({ name, steps, firstSource }: { name: string; steps: SetupStep[]; firstSource?: string }) {
  const required = steps.filter((step) => !step.optional),
    done = required.filter((step) => step.status === 'done').length;
  const next = required.find((step) => step.status !== 'done');
  return (
    <section aria-labelledby="overview-setup" className="grid gap-3">
      <div className="grid gap-2">
        <h2 id="overview-setup" className="text-base font-semibold">
          Set up {name}
        </h2>
        <div className="flex items-center gap-3">
          <Bar value={done} total={required.length} tone="primary" className="w-40" />
          <span className="text-muted-foreground tabular">
            {done} of {required.length} required steps done
          </span>
        </div>
      </div>
      <ol className="surface-group divide-y divide-hairline">
        {steps.map((step) => (
          <li key={step.key}>
            <SetupLink step={step} next={step === next} firstSource={firstSource} />
          </li>
        ))}
      </ol>
    </section>
  );
}

/** Where a step is done while it is open, and where its result is managed once it is done. */
function SetupLink({ step, next, firstSource }: { step: SetupStep; next: boolean; firstSource?: string }) {
  const row = { step, next },
    done = step.status === 'done';
  switch (step.key) {
    case 'source':
      return done ? (
        <StepAnchor to="/settings/sources" label="Sources" {...row} />
      ) : (
        <StepAnchor to="/settings/sources/new" label="Connect" {...row} />
      );
    case 'repositories':
      return done ? (
        <StepAnchor to="/settings/repositories" label="Repositories" {...row} />
      ) : firstSource ? (
        <StepAnchor to="/settings/sources/$connectionId/rules/new" params={{ connectionId: firstSource }} label="Choose" {...row} />
      ) : (
        <StepAnchor to="/settings/sources" label="Choose" {...row} />
      );
    case 'indexing':
      return (
        <StepAnchor
          to="/repositories"
          label={step.status === 'progress' || step.detail.includes(' of ') ? 'View progress' : 'Repositories'}
          {...row}
        />
      );
    case 'agent':
      return <StepAnchor to="/connect" label="Connect" {...row} />;
    case 'ai':
      return done ? (
        <StepAnchor to="/settings/ai/profiles" label="AI" {...row} />
      ) : step.status === 'progress' ? (
        <StepAnchor to="/settings/ai/profiles/new" label="Create profile" {...row} />
      ) : (
        <StepAnchor to="/settings/ai/providers/new" label="Add provider" {...row} />
      );
    case 'sign-in':
      return done ? (
        <StepAnchor to="/settings/sign-in" label="Sign-in" {...row} />
      ) : (
        <StepAnchor to="/settings/sign-in/new" label="Add connection" {...row} />
      );
  }
}

function Rows({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section className="grid gap-3">
      <h2 className="text-base font-semibold">{title}</h2>
      <ul className="surface-group divide-y divide-hairline">{children}</ul>
    </section>
  );
}

function AttentionRow({ item }: { item: AttentionItem }) {
  const props = { icon: AlertTriangleIcon, tone: 'warning' as const, title: item.title, detail: item.detail };
  return (
    <li>
      {item.kind === 'provider' ? (
        <RowAnchor to="/settings/ai/providers/$providerId" params={{ providerId: item.providerId }} label="Providers" {...props} />
      ) : item.kind === 'source' ? (
        <RowAnchor to="/settings/sources/$connectionId" params={{ connectionId: item.connectionId }} label="Sources" {...props} />
      ) : item.kind === 'integration' ? (
        <RowAnchor
          to="/settings/integrations/$integrationId"
          params={{ integrationId: item.integrationId }}
          label="Integrations"
          {...props}
        />
      ) : (
        <RowAnchor to="/settings/repositories" search={item.search} label="Repositories" {...props} />
      )}
    </li>
  );
}

type RowProps = AnchorHTMLAttributes<HTMLAnchorElement> & {
  icon: LucideIcon;
  tone?: 'warning';
  title: string;
  detail?: string;
  label: string;
};

const rowLink = cn(
  'flex items-center gap-3 px-4 py-3 text-foreground no-underline transition-colors duration-150 ease-out hover:bg-accent',
  'focus-visible:-outline-offset-2 [li:first-child>&]:rounded-t-lg [li:last-child>&]:rounded-b-lg',
);

/** A whole row that is one link: the condition in bold, its consequence muted, and the affected section or next step at the right. */
const RowAnchor = createLink(
  forwardRef<HTMLAnchorElement, RowProps>(({ icon: Icon, tone, title, detail, label, className, ...anchor }, ref) => (
    <a ref={ref} {...anchor} className={cn(rowLink, className)}>
      <Icon className={cn('size-4 shrink-0', tone === 'warning' ? 'text-warning' : 'text-muted-foreground')} aria-hidden="true" />
      <span className="min-w-0 flex-1">
        <span className="font-medium">{title}</span>
        {detail && <span className="text-muted-foreground"> {detail}</span>}
      </span>
      <span className="flex shrink-0 items-center gap-1 text-muted-foreground">
        {label}
        <ChevronRightIcon className="size-4" aria-hidden="true" />
      </span>
    </a>
  )),
);

type StepProps = AnchorHTMLAttributes<HTMLAnchorElement> & { step: SetupStep; next: boolean; label: string };

/** A setup step as one link: its status icon, title and detail, and the action or section at the right; the next required step is in the accent colour. */
const StepAnchor = createLink(
  forwardRef<HTMLAnchorElement, StepProps>(({ step, next, label, className, ...anchor }, ref) => {
    const {
      icon: Icon,
      className: tone,
      label: status,
    } = next && step.status === 'todo'
      ? { icon: CircleDotIcon, className: 'text-primary-accent', label: 'Next step' }
      : step.optional && step.status === 'todo'
        ? { icon: CircleDashedIcon, className: 'text-muted-foreground', label: 'To do' }
        : stepIcons[step.status];
    return (
      <a ref={ref} {...anchor} className={cn(rowLink, className)}>
        <Icon className={cn('size-4 shrink-0', tone)} aria-hidden="true" />
        <span className="grid min-w-0 flex-1">
          <span className="font-medium">
            {step.title}
            {step.optional && <span className="font-normal text-muted-foreground"> · optional</span>}
            <span className="sr-only">: {status}</span>
          </span>
          <span className="text-muted-foreground">{step.detail}</span>
        </span>
        <span className={cn('flex shrink-0 items-center gap-1', next ? 'font-medium text-primary-accent' : 'text-muted-foreground')}>
          {label}
          <ChevronRightIcon className="size-4" aria-hidden="true" />
        </span>
      </a>
    );
  }),
);

/** A thin proportion bar; the numbers it shows are in the text beside it. */
function Bar({ value, total, tone, className }: { value: number; total: number; tone: 'primary' | 'success'; className?: string }) {
  const share = total > 0 ? Math.min(100, Math.max(0, (value / total) * 100)) : 0;
  return (
    <span aria-hidden="true" className={cn('block h-1.5 overflow-hidden rounded-full bg-muted', className)}>
      <span className={cn('block h-full rounded-full', tone === 'primary' ? 'bg-primary' : 'bg-success')} style={{ width: `${share}%` }} />
    </span>
  );
}

function Marks({ marks }: { marks: MarkName[] }) {
  if (marks.length === 0) return null;
  return (
    <span className="flex flex-wrap gap-2.5">
      {marks.map((mark) => (
        <BrandMark key={mark} mark={mark} className="size-5" />
      ))}
    </span>
  );
}

type TileProps = AnchorHTMLAttributes<HTMLAnchorElement> & {
  icon: LucideIcon;
  title: string;
  condition: Condition | 'pending' | 'error';
  footer?: ReactNode;
};

const TileLink = forwardRef<HTMLAnchorElement, TileProps>(({ icon: Icon, title, condition, footer, className, ...anchor }, ref) => (
  <a
    ref={ref}
    {...anchor}
    className={cn(
      'surface-group grid content-start gap-1 p-4 text-foreground no-underline transition-colors duration-150 ease-out',
      'hover:bg-accent focus-visible:-outline-offset-2',
      className,
    )}
  >
    <h3 className="mb-1 flex items-center gap-2 font-semibold">
      <Icon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
      {title}
    </h3>
    {condition === 'pending' ? (
      <Loading>Loading…</Loading>
    ) : condition === 'error' ? (
      <span className="text-muted-foreground">This could not be loaded.</span>
    ) : (
      <>
        <span className="tabular">{condition.summary}</span>
        {condition.problem && (
          <span className="flex items-center gap-1.5 font-medium text-warning">
            <AlertTriangleIcon className="size-4 shrink-0" aria-hidden="true" />
            {condition.problem}
          </span>
        )}
        {condition.detail && <span className="text-muted-foreground tabular">{condition.detail}</span>}
      </>
    )}
    {footer && <span className="mt-auto block pt-3">{footer}</span>}
  </a>
));
TileLink.displayName = 'TileLink';

const Tile = createLink(TileLink);
