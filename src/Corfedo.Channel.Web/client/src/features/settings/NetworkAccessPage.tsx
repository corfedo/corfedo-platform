import { useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { browserSetNetworkPolicy, type BrowserNetworkPolicy } from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { Callout, Failure, Loading, PageTitle } from '../../components/Primitives';
import { DialogSetting, SettingDialog, SettingRow, SettingRows, type SettingDialogClose } from '../../components/corfedo/SettingRows';
import { tenantQuery } from '../access/queries';
import { draftNetworks, NetworkFields, networkDraft, type NetworkDraft } from './NetworkFields';
import { listAdmits, maximumWorkspaceNetworks } from './networks';
import { networkPolicyQuery, settingsKeys } from './queries';

/** `/settings/network-access`: the networks every sign-in, browser, API, MCP and token request of the workspace must come from. */
export function NetworkAccessPage() {
  const scope = useSecurityScope();
  const query = useQuery(networkPolicyQuery(scope));
  const tenant = useQuery(tenantQuery(scope)).data;
  const writable =
    tenant?.permissions.some((permission) => permission === 'ClientApplicationsWrite' || permission === 'SignInWrite') ?? false;
  const title = <PageTitle title="Network access">Where {tenant?.name ?? 'this workspace'} can be used from.</PageTitle>;
  if (query.isPending)
    return (
      <>
        {title}
        <Loading>Loading network access…</Loading>
      </>
    );
  if (query.isError)
    return (
      <>
        {title}
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return (
    <div className="max-w-3xl">
      {title}
      <Policy policy={query.data} writable={writable} />
    </div>
  );
}

function Policy({ policy, writable }: { policy: BrowserNetworkPolicy; writable: boolean }) {
  const networks = policy.networks ?? null;
  return (
    <SettingRows>
      <SettingRow
        name="Your address"
        value={
          policy.currentAddress ? (
            <>
              Corfedo sees your address as <span className="font-mono text-code text-foreground">{policy.currentAddress}</span>. If this is
              your proxy’s address, ask whoever runs Corfedo to set its trusted proxies before you limit networks.
            </>
          ) : (
            'Corfedo cannot see your address.'
          )
        }
      />
      <DialogSetting
        name="Allowed networks"
        label="Change allowed networks"
        writable={writable}
        value={
          networks ? (
            <span className="mt-1 grid gap-0.5">
              {networks.map((entry) => (
                <span key={entry} className="font-mono text-code text-foreground">
                  {entry}
                </span>
              ))}
            </span>
          ) : (
            'Any network.'
          )
        }
        dialog={(close) => <Editor policy={policy} onClose={close} />}
      />
    </SettingRows>
  );
}

function Editor({ policy, onClose }: { policy: BrowserNetworkPolicy; onClose: SettingDialogClose }) {
  const scope = useSecurityScope();
  // The editor opens only for those who may change the list, so the save follows the scope's write policy alone.
  const write = useWriteAction();
  const [draft, setDraft] = useState<NetworkDraft>(() => networkDraft(policy.networks));
  const [attempted, setAttempted] = useState(false);
  const result = draftNetworks(draft, maximumWorkspaceNetworks);
  const excludesCaller =
    result.networks && !result.problem && policy.currentAddress ? listAdmits(result.networks, policy.currentAddress) === false : false;
  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetNetworkPolicy({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: { networks: result.networks, expectedRevision: policy.revision },
          }),
        ),
      ),
    onSuccess: (next) => {
      scope.queries.setQueryData(settingsKeys.networkPolicy(scope), next);
      onClose('saved');
    },
  });
  const submit = () => {
    setAttempted(true);
    if (!result.problem && !excludesCaller) save.mutate();
  };
  return (
    <SettingDialog
      title="Allowed networks"
      description="The networks this workspace can be used from."
      wide
      action="Save"
      write={write}
      pending={save.isPending}
      error={save.error}
      errorTitle="The setting was not saved"
      onSubmit={submit}
      onClose={onClose}
    >
      <NetworkFields
        draft={draft}
        onChange={setDraft}
        anyLabel="Any network"
        maximum={maximumWorkspaceNetworks}
        problem={attempted ? result.problem : undefined}
      />
      {draft.restricted && (
        <Callout tone="warning">
          After saving, the API, MCP clients, the CLI, the SDKs and this browser stop working from other networks. Hosted MCP clients such
          as claude.ai connect from their provider’s networks.
        </Callout>
      )}
      {excludesCaller && (
        <p role="alert" className="text-danger">
          The list leaves out your address, {policy.currentAddress}. Add it, or you would lose access to this workspace.
        </p>
      )}
    </SettingDialog>
  );
}
