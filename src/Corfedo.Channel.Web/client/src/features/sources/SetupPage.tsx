import { useId, useState, type FormEvent } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { ExternalLinkIcon, Loader2Icon } from 'lucide-react';
import { browserCreateForgeConnection } from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { Failure, PageTitle } from '../../components/Primitives';
import { SetupStep } from '../../components/corfedo/SetupSteps';
import { Field } from '../connect/ApiKeyForm';
import { credential, host, kindInfo, missingField, originInput, providerLabels } from './kinds';
import { instructions, option as findOption, type InstructionStep, type SetupOption, type SourceOptionId } from './options';
import { CredentialFields } from './parts';
import { refreshSources } from './queries';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import { Input } from '@/components/ui/input';

/** The setup page of one option: the server, instructions for the forge, then the credential. Saving tests it on the forge; success opens the connection. */
export function SetupPage({ optionId }: { optionId: SourceOptionId }) {
  const navigate = useNavigate();
  const writable = offered(useWriteAction('SourcesWrite'));
  const option = findOption(optionId);
  const trail = (
    <>
      <Link to="/settings/sources" className="hover:underline">
        Sources
      </Link>
      <span aria-hidden="true"> / </span>
      <Link to="/settings/sources/new" className="hover:underline">
        Add connection
      </Link>
    </>
  );
  return (
    <div className="max-w-3xl">
      <PageTitle title={option.title} page={`${option.title} · Add connection`} trail={trail}>
        {option.line}
      </PageTitle>
      {writable ? (
        <ConnectionForm
          option={option}
          onSaved={(connectionId) => void navigate({ to: '/settings/sources/$connectionId', params: { connectionId }, replace: true })}
        />
      ) : (
        <p className="text-muted-foreground">You do not have permission to add connections in this workspace.</p>
      )}
    </div>
  );
}

function ConnectionForm({ option, onSaved }: { option: SetupOption; onSaved: (connectionId: string) => void }) {
  const write = useWriteAction('SourcesWrite');
  const scope = useSecurityScope();
  const id = useId();
  const info = kindInfo(option.kind);
  const [selfHosted, setSelfHosted] = useState(false);
  const [server, setServer] = useState('');
  const [name, setName] = useState(providerLabels[option.provider]);
  const [values, setValues] = useState<Record<string, string>>({});
  const [attempted, setAttempted] = useState(false);
  const mode = info.origin;
  const entered = mode.mode === 'required' || (mode.mode === 'optional' && selfHosted);
  const origin = entered ? originInput(server) : undefined;
  const missing = !name.trim() ? 'name' : origin?.error ? 'origin' : missingField(info.kind, values)?.name;
  const steps = instructions(option, {
    origin: origin?.origin,
    web: window.location.origin,
    slug: window.location.hostname.split('.')[0],
    fields: values,
  });
  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserCreateForgeConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: {
              provider: option.provider,
              credentialKind: info.kind,
              name: name.trim(),
              forgeOrigin: origin?.origin ?? null,
              expectedRevision: '0',
              credential: credential(info.kind, values),
            },
          }),
        ),
      ),
    onSuccess: (connection) => {
      refreshSources(scope);
      onSaved(connection.forgeConnectionId);
    },
  });
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setAttempted(true);
    if (!missing) save.mutate();
  };
  return (
    <form noValidate onSubmit={submit} aria-label={option.title} aria-busy={save.isPending} className="grid gap-8">
      <div className="grid gap-4">
        {mode.mode === 'optional' && (
          <label className="flex w-fit cursor-pointer items-center gap-2.5">
            <Checkbox checked={selfHosted} onCheckedChange={(checked) => setSelfHosted(checked === true)} />
            {mode.selfHosted}
          </label>
        )}
        {entered ? (
          <Field
            id={`${id}-origin`}
            label="Server URL"
            hint="The address you open the forge at, without a path."
            error={attempted ? origin?.error : undefined}
          >
            <Input
              id={`${id}-origin`}
              type="url"
              inputMode="url"
              value={server}
              onChange={(event) => setServer(event.target.value)}
              maxLength={512}
              autoComplete="off"
              spellCheck={false}
              placeholder={mode.placeholder}
              aria-invalid={attempted && !!origin?.error}
              aria-describedby={`${id}-origin-hint`}
              className="max-w-[28rem] font-mono"
            />
          </Field>
        ) : (
          <p className="text-muted-foreground">
            Connects to <span className="font-mono text-code text-foreground">{host(mode.cloud)}</span>.
          </p>
        )}
      </div>
      {steps.map((step, index) => (
        <Instruction key={step.title} number={index + 1} step={step} />
      ))}
      <SetupStep number={steps.length + 1} title="Save the connection">
        <Field
          id={`${id}-name`}
          label="Name"
          hint="Shown in Sources and on repositories this connection links."
          error={attempted && missing === 'name' ? 'Enter a name.' : undefined}
        >
          <Input
            id={`${id}-name`}
            value={name}
            onChange={(event) => setName(event.target.value)}
            maxLength={200}
            autoComplete="off"
            aria-invalid={attempted && missing === 'name'}
            aria-describedby={`${id}-name-hint`}
            className="max-w-[20rem]"
          />
        </Field>
        <CredentialFields
          kind={info.kind}
          idPrefix={id}
          values={values}
          onChange={(field, value) => setValues((current) => ({ ...current, [field]: value }))}
          invalid={attempted ? missing : undefined}
        />
        <p className="max-w-[75ch] text-muted-foreground">
          <span className="font-medium text-foreground">Access needed:</span> {info.access} Saved credentials are never shown again.
        </p>
        {save.isError && <Failure className="my-0" error={save.error} title="The connection was not saved" />}
        <div className="flex flex-wrap gap-2">
          <WriteButton action={write} type="submit" disabled={save.isPending}>
            {save.isPending && <Loader2Icon className="animate-spin" aria-hidden="true" />}
            {save.isPending ? 'Testing…' : 'Test and save'}
          </WriteButton>
          <Button asChild variant="outline">
            <Link to="/settings/sources">Cancel</Link>
          </Button>
        </div>
      </SetupStep>
    </form>
  );
}

/** One instruction: its sentence, then the forge page it names (in a new tab) or what that link waits for. */
function Instruction({ number, step }: { number: number; step: InstructionStep }) {
  return (
    <SetupStep number={number} title={step.title} description={step.text}>
      {step.link ? (
        <a href={step.link.href} target="_blank" rel="noreferrer" className="inline-flex w-fit items-center gap-1.5 font-medium link">
          {step.link.label}
          <ExternalLinkIcon className="size-4" aria-hidden="true" />
        </a>
      ) : (
        step.missing && <p className="text-muted-foreground">{step.missing}</p>
      )}
    </SetupStep>
  );
}
