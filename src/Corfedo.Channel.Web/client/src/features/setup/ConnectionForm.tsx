import { useId, useState, type FormEvent, type ReactNode } from 'react';
import { AlertTriangleIcon, ChevronDownIcon, ExternalLinkIcon, PlusIcon, XIcon } from 'lucide-react';
import type { BrowserBundledProvider, BrowserSignInConditionKind, BrowserSignInTemplate } from '../../api/generated';
import { testSignInFailure, type SignInFailureReason } from '../../app/tenants';
import type { WriteAction } from '../../app/writeAction';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { CopyButton } from '../../components/corfedo/CodeSnippet';
import { SetupStep } from '../../components/corfedo/SetupSteps';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { cn } from '@/lib/utils';
import { applyTemplate, mappingSummary, offeredTemplates, templates, type ConnectionDraft, type SignInOption } from './templates';

/**
 * The provider template, issuer, client, who can join and claim mapping of a connection. A template fills the mapping, which stays editable;
 * an existing connection keeps its client secret unless a new one is entered. With `bundled`, the installation's account service is offered:
 * its issuer and client are fixed and its secret stays with the installation. With `option` the template is fixed and the form is the
 * setup page's numbered steps, with the claim mapping collapsed to one line; `notice` sits above its buttons. `write` says whether it can be
 * saved; the setup page's forms always can.
 */
export function ConnectionForm({
  initial,
  existing,
  busy,
  submit,
  cancel,
  bundled,
  option,
  notice,
  write = { disabled: false },
}: {
  initial: ConnectionDraft;
  existing: boolean;
  busy: boolean;
  submit: (draft: ConnectionDraft) => void;
  cancel?: () => void;
  bundled?: BrowserBundledProvider | null;
  option?: SignInOption;
  notice?: ReactNode;
  write?: WriteAction;
}) {
  const id = useId();
  const [draft, setDraft] = useState(initial);
  const template = templates[draft.template];
  const fixed = draft.template === 'Bundled' && bundled != null;
  const choose = (value: BrowserSignInTemplate) =>
    setDraft((current) => {
      const next = applyTemplate(current, value);
      if (value === 'Bundled' && bundled) return { ...next, issuer: bundled.issuer, clientId: bundled.clientId };
      return current.template === 'Bundled' ? { ...next, issuer: '', clientId: '' } : next;
    });
  const set = (change: Partial<ConnectionDraft>) => setDraft((current) => ({ ...current, ...change }));
  const field = (name: keyof ConnectionDraft) => `${id}-${name}`;
  const onSubmit = (event: FormEvent) => {
    event.preventDefault();
    submit(draft);
  };
  const buttons = (
    <div className="flex flex-wrap gap-2">
      <WriteButton action={write} type="submit" disabled={busy}>
        {busy ? 'Saving…' : option ? 'Save draft' : existing ? 'Save changes' : 'Save connection'}
      </WriteButton>
      {cancel && (
        <Button type="button" variant="outline" onClick={cancel} disabled={busy}>
          Cancel
        </Button>
      )}
    </div>
  );
  if (option)
    return (
      <form className="grid gap-8" aria-label={`Add ${template.label} sign-in`} aria-busy={busy} onSubmit={onSubmit}>
        <SetupStep number={1} title="Register an application" description={option.register}>
          {option.console && (
            <a
              href={option.console.href}
              target="_blank"
              rel="noreferrer"
              className="inline-flex w-fit items-center gap-1.5 font-medium link"
            >
              {option.console.label}
              <ExternalLinkIcon className="size-4" aria-hidden="true" />
              <span className="sr-only">(opens in a new tab)</span>
            </a>
          )}
        </SetupStep>
        <SetupStep number={2} title="Enter the application details">
          <DetailFields draft={draft} set={set} field={field} fixed={fixed} existing={existing} issuerHint={option.issuerHint} />
        </SetupStep>
        <SetupStep number={3} title="Choose who can join">
          <WhoCanJoin draft={draft} set={set} />
        </SetupStep>
        <ClaimMapping draft={draft} set={set} field={field} />
        <SetupStep number={4} title="Save the draft" description="Nobody can sign in through a draft until you test and activate it.">
          {notice}
          {buttons}
        </SetupStep>
      </form>
    );
  return (
    <form className="grid gap-4" onSubmit={onSubmit}>
      <div className="grid gap-2">
        <Label htmlFor={field('template')}>Provider</Label>
        <NativeSelect
          id={field('template')}
          className="w-full"
          value={draft.template}
          onChange={(event) => choose(event.target.value as BrowserSignInTemplate)}
        >
          {offeredTemplates(bundled != null, initial.template).map((value) => (
            <NativeSelectOption key={value} value={value}>
              {templates[value].label}
            </NativeSelectOption>
          ))}
        </NativeSelect>
        <p className="max-w-[65ch] text-muted-foreground">{template.hint}</p>
      </div>
      <DetailFields draft={draft} set={set} field={field} fixed={fixed} existing={existing} />
      <fieldset className="grid gap-3 rounded-lg border p-4">
        <legend className="px-1 font-medium">Claim mapping</legend>
        <MappingFields draft={draft} set={set} field={field} />
      </fieldset>
      <fieldset className="grid gap-3 rounded-lg border p-4">
        <legend className="px-1 font-medium">Who can join</legend>
        <WhoCanJoin draft={draft} set={set} />
      </fieldset>
      {notice}
      {buttons}
    </form>
  );
}

type Fields = { draft: ConnectionDraft; set: (change: Partial<ConnectionDraft>) => void; field: (name: keyof ConnectionDraft) => string };

function DetailFields({
  draft,
  set,
  field,
  fixed,
  existing,
  issuerHint,
}: Fields & { fixed: boolean; existing: boolean; issuerHint?: string }) {
  const template = templates[draft.template];
  return (
    <div className="grid max-w-[30rem] gap-4">
      <div className="grid gap-1.5">
        <Label htmlFor={field('name')}>Name</Label>
        <Input
          id={field('name')}
          value={draft.name}
          onChange={(event) => set({ name: event.target.value })}
          required
          maxLength={200}
          className="max-w-[20rem]"
        />
        <p className="text-muted-foreground">On the sign-in button: Continue with {draft.name || '…'}.</p>
      </div>
      <div className="grid gap-1.5">
        <Label htmlFor={field('issuer')}>Issuer URL</Label>
        <Input
          id={field('issuer')}
          type="url"
          value={draft.issuer}
          onChange={(event) => set({ issuer: event.target.value })}
          required
          className="font-mono text-code"
          readOnly={fixed || template.issuer !== undefined}
          placeholder={template.issuerPlaceholder}
          autoComplete="off"
          spellCheck={false}
        />
        {issuerHint && <p className="text-muted-foreground">{issuerHint}</p>}
      </div>
      <div className="grid gap-4 sm:grid-cols-2">
        <div className="grid content-start gap-1.5">
          <Label htmlFor={field('clientId')}>Client ID</Label>
          <Input
            id={field('clientId')}
            value={draft.clientId}
            onChange={(event) => set({ clientId: event.target.value })}
            required
            maxLength={256}
            readOnly={fixed}
            autoComplete="off"
            spellCheck={false}
            className="font-mono text-code"
          />
        </div>
        {fixed ? (
          <div className="grid content-start gap-1.5">
            <span className="font-medium">Client secret</span>
            <p className="text-muted-foreground">Provided by this installation.</p>
          </div>
        ) : (
          <div className="grid content-start gap-1.5">
            <Label htmlFor={field('clientSecret')}>Client secret</Label>
            <Input
              id={field('clientSecret')}
              type="password"
              value={draft.clientSecret}
              onChange={(event) => set({ clientSecret: event.target.value })}
              required={!existing}
              autoComplete="new-password"
            />
            {existing && <p className="text-muted-foreground">Leave empty to keep the current secret.</p>}
          </div>
        )}
      </div>
    </div>
  );
}

function MappingFields({ draft, set, field }: Fields) {
  return (
    <>
      <div className="grid gap-1.5">
        <Label htmlFor={field('subjectMapping')}>Identity key</Label>
        <NativeSelect
          id={field('subjectMapping')}
          className="w-full"
          value={draft.subjectMapping}
          onChange={(event) => set({ subjectMapping: event.target.value as ConnectionDraft['subjectMapping'] })}
        >
          <NativeSelectOption value="Subject">Subject (sub)</NativeSelectOption>
          {draft.template === 'EntraId' && <NativeSelectOption value="EntraObjectId">Entra object ID (tid and oid)</NativeSelectOption>}
        </NativeSelect>
      </div>
      <div className="grid gap-4 sm:grid-cols-2">
        <div className="grid gap-1.5">
          <Label htmlFor={field('emailClaim')}>Email claim</Label>
          <Input
            id={field('emailClaim')}
            value={draft.emailClaim}
            onChange={(event) => set({ emailClaim: event.target.value })}
            maxLength={100}
            spellCheck={false}
            className="font-mono text-code"
          />
        </div>
        <div className="grid gap-1.5">
          <Label htmlFor={field('displayNameClaim')}>Display name claim</Label>
          <Input
            id={field('displayNameClaim')}
            value={draft.displayNameClaim}
            onChange={(event) => set({ displayNameClaim: event.target.value })}
            maxLength={100}
            spellCheck={false}
            className="font-mono text-code"
          />
        </div>
      </div>
      <div className="grid gap-4 sm:grid-cols-2">
        <div className="grid content-start gap-1.5">
          <Label htmlFor={field('groupsClaim')}>Groups claim (optional)</Label>
          <Input
            id={field('groupsClaim')}
            value={draft.groupsClaim}
            onChange={(event) => set({ groupsClaim: event.target.value })}
            maxLength={100}
            spellCheck={false}
            className="font-mono text-code"
            aria-describedby={`${field('groupsClaim')}-hint`}
          />
        </div>
        {draft.groupsClaim.trim() && (
          <div className="grid content-start gap-1.5">
            <Label htmlFor={field('groupsClaimAbsent')}>When the claim is missing</Label>
            <NativeSelect
              id={field('groupsClaimAbsent')}
              className="w-full"
              value={draft.groupsClaimAbsent}
              onChange={(event) => set({ groupsClaimAbsent: event.target.value as ConnectionDraft['groupsClaimAbsent'] })}
            >
              <NativeSelectOption value="NoGroups">No groups</NativeSelectOption>
              <NativeSelectOption value="Error">Fail the sign-in</NativeSelectOption>
            </NativeSelect>
          </div>
        )}
        <p id={`${field('groupsClaim')}-hint`} className="max-w-[65ch] text-muted-foreground sm:col-span-2">
          Places people in groups whose members come from sign-in. {templates[draft.template].groups}
        </p>
      </div>
    </>
  );
}

/** The claim mapping as one line naming the values, with Change revealing its fields. */
function ClaimMapping(props: Fields) {
  const [open, setOpen] = useState(false);
  const { draft } = props;
  const defaults = templates[draft.template];
  const unchanged =
    draft.subjectMapping === defaults.subjectMapping &&
    draft.emailClaim === defaults.emailClaim &&
    draft.displayNameClaim === defaults.displayNameClaim &&
    !draft.groupsClaim;
  return (
    <section className="grid gap-4 border-y py-4" aria-labelledby={props.field('subjectMapping') + '-heading'}>
      <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
        <div className="grid min-w-0 gap-0.5">
          <h2 id={props.field('subjectMapping') + '-heading'} className="font-semibold">
            Claim mapping
          </h2>
          <p className="text-muted-foreground">
            {unchanged ? 'Defaults: ' : ''}
            {mappingSummary(draft)}
          </p>
        </div>
        <Button type="button" variant="ghost" aria-expanded={open} onClick={() => setOpen((value) => !value)}>
          Change
          <ChevronDownIcon className={cn('transition-transform duration-150', open && 'rotate-180')} aria-hidden="true" />
        </Button>
      </div>
      {open && (
        <div className="grid max-w-[30rem] gap-4">
          <MappingFields {...props} />
        </div>
      )}
    </section>
  );
}

/** Anyone the provider authenticates, or only people whose sign-in meets every condition (claim, match, value). */
export function WhoCanJoin({ draft, set }: Pick<Fields, 'draft' | 'set'>) {
  const id = useId();
  const restrict = (restricted: boolean) =>
    set({
      restricted,
      conditions: restricted && draft.conditions.length === 0 ? [{ claim: '', kind: 'Equals', value: '' }] : draft.conditions,
    });
  return (
    <div className="grid gap-3">
      <RadioGroup
        value={draft.restricted ? 'restricted' : 'anyone'}
        onValueChange={(value) => restrict(value === 'restricted')}
        aria-label="Who can join"
        className="gap-3"
      >
        <div className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-2.5 gap-y-0.5">
          <RadioGroupItem id={`${id}-anyone`} value="anyone" className="mt-0.5" aria-describedby={`${id}-anyone-line`} />
          <Label htmlFor={`${id}-anyone`}>Anyone authenticated by this provider</Label>
          <p id={`${id}-anyone-line`} className="col-start-2 text-muted-foreground">
            They become members of this workspace.
          </p>
        </div>
        <div className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-2.5 gap-y-0.5">
          <RadioGroupItem id={`${id}-restricted`} value="restricted" className="mt-0.5" aria-describedby={`${id}-restricted-line`} />
          <Label htmlFor={`${id}-restricted`}>Only people who meet every condition</Label>
          <p id={`${id}-restricted-line`} className="col-start-2 text-muted-foreground">
            Others can’t sign in to this workspace through it.
          </p>
        </div>
      </RadioGroup>
      {draft.restricted && (
        <div className="grid gap-2 sm:ml-6.5">
          {draft.conditions.map((condition, index) => {
            const change = (value: Partial<typeof condition>) =>
              set({ conditions: draft.conditions.map((current, at) => (at === index ? { ...current, ...value } : current)) });
            // Removing the last condition admits anyone, which the choice above then says.
            const remove = () => {
              const conditions = draft.conditions.filter((_, at) => at !== index);
              set({ conditions, restricted: conditions.length > 0 });
            };
            return (
              <div key={index} className="grid items-end gap-2 sm:grid-cols-[minmax(0,1fr)_8rem_minmax(0,1.3fr)_auto]">
                <div className="grid gap-1">
                  <Label htmlFor={`${id}-claim-${index}`}>Claim</Label>
                  <Input
                    id={`${id}-claim-${index}`}
                    value={condition.claim}
                    onChange={(event) => change({ claim: event.target.value })}
                    required
                    maxLength={100}
                    spellCheck={false}
                    className="font-mono text-code"
                  />
                </div>
                <div className="grid gap-1">
                  <Label htmlFor={`${id}-kind-${index}`}>Match</Label>
                  <NativeSelect
                    id={`${id}-kind-${index}`}
                    value={condition.kind}
                    onChange={(event) => change({ kind: event.target.value as BrowserSignInConditionKind })}
                  >
                    <NativeSelectOption value="Equals">equals</NativeSelectOption>
                    <NativeSelectOption value="Contains">contains</NativeSelectOption>
                  </NativeSelect>
                </div>
                <div className="grid gap-1">
                  <Label htmlFor={`${id}-value-${index}`}>Value</Label>
                  <Input
                    id={`${id}-value-${index}`}
                    value={condition.value}
                    onChange={(event) => change({ value: event.target.value })}
                    required
                    spellCheck={false}
                    className="font-mono text-code"
                  />
                </div>
                <Button type="button" variant="ghost" size="icon" aria-label={`Remove condition ${index + 1}`} onClick={remove}>
                  <XIcon />
                </Button>
              </div>
            );
          })}
          <Button
            type="button"
            variant="ghost"
            size="sm"
            className="w-fit"
            onClick={() => set({ conditions: [...draft.conditions, { claim: '', kind: 'Equals', value: '' }] })}
          >
            <PlusIcon />
            Add condition
          </Button>
        </div>
      )}
    </div>
  );
}

/** The redirect URI to register at the provider, with where the template's provider registers it. */
export function Callback({ url, template }: { url: string; template?: BrowserSignInTemplate }) {
  return (
    <div className="grid gap-1">
      <span className="font-medium">Callback URL</span>
      <div className="flex min-w-0 items-center gap-2 rounded-md border bg-muted px-3 py-1.5">
        <code className="min-w-0 flex-1 break-all font-mono text-sm">{url}</code>
        <CopyButton text={url} label="Copy callback URL" iconOnly />
      </div>
      <p className="max-w-[75ch] text-muted-foreground">
        {template ? templates[template].registration : 'Register it as the redirect URI of the client at the provider.'}
      </p>
    </div>
  );
}

/** A test or verification sign-in that returned without completing, shown where its result would appear; `retry` starts another. */
export function TestSignInFailure({
  reason,
  attempt,
  retry,
}: {
  reason: SignInFailureReason;
  attempt: 'test' | 'verification';
  retry?: () => void;
}) {
  const { title, message } = testSignInFailure(reason, attempt);
  return (
    <div role="alert" className="flex gap-3 rounded-lg bg-danger-container px-4 py-3 text-danger">
      <AlertTriangleIcon className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
      <div className="grid min-w-0 gap-1">
        <strong className="font-medium">{title}</strong>
        <p className="max-w-[75ch] text-foreground">{message}</p>
        {retry && (
          <Button type="button" variant="outline" size="sm" className="mt-2 w-fit border-current text-danger" onClick={retry}>
            {attempt === 'test' ? 'Test sign-in again' : 'Verify sign-in again'}
          </Button>
        )}
      </div>
    </div>
  );
}
