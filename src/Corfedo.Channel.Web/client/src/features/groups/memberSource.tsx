import { useId } from 'react';
import { useQuery } from '@tanstack/react-query';
import type { BrowserGroupClaims, BrowserGroupSummary } from '../../api/generated';
import { useSecurityScope } from '../../app/context';
import { signInConnectionsQuery } from '../signin/queries';
import { templates } from '../setup/templates';
import { Label } from '@/components/ui/label';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { Textarea } from '@/components/ui/textarea';

/** Where a group's members come from, as the groups list and the group page name it. */
export const sourceLabel = (group: BrowserGroupSummary) =>
  group.source === 'SignInClaims'
    ? `Sign-in via ${group.sourceConnectionName ?? 'a removed connection'}`
    : group.source === 'Directory'
      ? `Provisioned by ${group.sourceDirectory?.connectionName ?? 'a directory'}`
      : 'Manual';

/** The members choice of a group form: added here, or from one connection's groups claim with the values, one per line. */
export type SourceDraft = { claims: boolean; connectionId: string; values: string };

export const sourceDraft = (group?: BrowserGroupSummary, values: string[] = []): SourceDraft => ({
  claims: group?.source === 'SignInClaims',
  connectionId: group?.sourceConnectionId ?? '',
  values: values.join('\n'),
});

/** Claim values as typed: one per line, trimmed, without empty lines and repeats. */
export const claimValues = (text: string) => [
  ...new Set(
    text
      .split('\n')
      .map((line) => line.trim())
      .filter(Boolean),
  ),
];

/** The claims source of a draft; null for manual members, undefined while a claims source is incomplete. */
export function claimsOf(draft: SourceDraft): BrowserGroupClaims | null | undefined {
  if (!draft.claims) return null;
  const values = claimValues(draft.values);
  return draft.connectionId && values.length > 0 ? { connectionId: draft.connectionId, values } : undefined;
}

/**
 * Whether changing the source to `next` clears the members, as the server decides: a claims source clears them unless it keeps the same
 * connection and every current value; manual keeps them.
 */
export function clearsMembers(group: BrowserGroupSummary, current: string[], next: BrowserGroupClaims | null) {
  if (next === null) return false;
  return (
    group.source !== 'SignInClaims' ||
    group.sourceConnectionId !== next.connectionId ||
    current.some((value) => !next.values.includes(value))
  );
}

/** Manual members, or a sign-in connection that reads a groups claim with the claim values that place people in the group. */
export function SourceFields({ draft, set }: { draft: SourceDraft; set: (draft: SourceDraft) => void }) {
  const id = useId();
  const scope = useSecurityScope();
  const connections = useQuery(signInConnectionsQuery(scope));
  const offered = connections.data?.connections.filter((connection) => connection.readsGroups) ?? [];
  const chosen = offered.find((connection) => connection.connectionId === draft.connectionId);
  const choose = (claims: boolean) =>
    set({ ...draft, claims, connectionId: draft.connectionId || (offered.length === 1 ? offered[0].connectionId : '') });
  return (
    <fieldset className="grid gap-3">
      <legend className="mb-1 font-medium">Members</legend>
      <RadioGroup
        value={draft.claims ? 'claims' : 'manual'}
        onValueChange={(value) => choose(value === 'claims')}
        aria-label="Members"
        className="gap-3"
      >
        <div className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-2.5 gap-y-0.5">
          <RadioGroupItem id={`${id}-manual`} value="manual" className="mt-0.5" aria-describedby={`${id}-manual-line`} />
          <Label htmlFor={`${id}-manual`}>Added here</Label>
          <p id={`${id}-manual-line`} className="col-start-2 text-muted-foreground">
            Administrators add and remove members on the group’s page.
          </p>
        </div>
        <div className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-2.5 gap-y-0.5">
          <RadioGroupItem
            id={`${id}-claims`}
            value="claims"
            className="mt-0.5"
            aria-describedby={`${id}-claims-line`}
            disabled={offered.length === 0 && !draft.claims}
          />
          <Label htmlFor={`${id}-claims`}>From sign-in</Label>
          <p id={`${id}-claims-line`} className="col-start-2 text-muted-foreground">
            {connections.isPending
              ? 'Loading sign-in connections…'
              : offered.length === 0
                ? 'No sign-in connection reads a groups claim. Set one in the connection’s claim mapping.'
                : 'People join when their identity provider lists one of the values at sign-in.'}
          </p>
        </div>
      </RadioGroup>
      {draft.claims && (
        <div className="grid gap-4 sm:ml-6.5">
          <div className="grid gap-1.5">
            <Label htmlFor={`${id}-connection`}>Sign-in connection</Label>
            <NativeSelect
              id={`${id}-connection`}
              className="w-full"
              value={draft.connectionId}
              onChange={(event) => set({ ...draft, connectionId: event.target.value })}
            >
              {!chosen && <NativeSelectOption value="">Choose a connection</NativeSelectOption>}
              {offered.map((connection) => (
                <NativeSelectOption key={connection.connectionId} value={connection.connectionId}>
                  {connection.name}
                </NativeSelectOption>
              ))}
            </NativeSelect>
          </div>
          <div className="grid gap-1.5">
            <Label htmlFor={`${id}-values`}>Group values, one per line</Label>
            <Textarea
              id={`${id}-values`}
              value={draft.values}
              onChange={(event) => set({ ...draft, values: event.target.value })}
              rows={4}
              spellCheck={false}
              className="font-mono text-code"
              aria-describedby={`${id}-values-hint`}
            />
            <p id={`${id}-values-hint`} className="max-w-xl text-muted-foreground">
              Matched exactly as the provider sends them.
              {chosen && ` ${templates[chosen.template].groups}`}
            </p>
          </div>
        </div>
      )}
    </fieldset>
  );
}
