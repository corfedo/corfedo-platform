import { useId, useState, type FormEvent } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { BracesIcon, CloudIcon, ExternalLinkIcon, Loader2Icon } from 'lucide-react';
import {
  browserCreateAiProvider,
  browserTestAiProvider,
  type BrowserAiProviderCredential,
  type BrowserAiProviderKind,
  type BrowserAiProviderProtocol,
} from '../../api/generated';
import { NetworkError, nameFailure, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { Callout, Failure, PageTitle } from '../../components/Primitives';
import { LinkTile, linkTileGrid } from '../../components/corfedo/LinkTile';
import { BrandMark } from '../../components/corfedo/brand/BrandMark';
import { SetupStep } from '../../components/corfedo/SetupSteps';
import { Field } from '../connect/ApiKeyForm';
import { CredentialFields, credentialInput, emptyCredential, serviceAccountKey, type CredentialDraft } from './CredentialFields';
import {
  listsModels,
  protocolLabels,
  providerEndpoints,
  providerKindLabels,
  providerMarks,
  providerOptions,
  providerProtocols,
  type ProviderOption,
} from './model';
import { refreshAiSettings } from './queries';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { cn } from '@/lib/utils';

/** The provider's logo; the cloud services and an OpenAI-compatible endpoint show a generic icon. */
export function ProviderIcon({ kind, className = 'size-6' }: { kind: BrowserAiProviderKind; className?: string }) {
  const mark = providerMarks[kind];
  if (mark) return <BrandMark mark={mark} className={className} />;
  const Icon = kind === 'Bedrock' || kind === 'Foundry' || kind === 'Vertex' ? CloudIcon : BracesIcon;
  return <Icon className={cn('shrink-0 text-foreground', className)} aria-hidden="true" />;
}

const providersLink = (
  <Link to="/settings/ai/providers" className="hover:underline">
    Providers
  </Link>
);

/** `/settings/ai/providers/new`: one tile per provider type, each opening its setup page. */
export function ProviderPickerPage() {
  return (
    <>
      <PageTitle title="Add provider" trail={providersLink}>
        The AI service that answers members’ questions.
      </PageTitle>
      <nav aria-label="Provider types">
        <ul className={linkTileGrid}>
          {providerOptions.map((option) => (
            <li key={option.slug} className="grid">
              <LinkTile
                to="/settings/ai/providers/new/$kind"
                params={{ kind: option.slug }}
                icon={<ProviderIcon kind={option.kind} />}
                title={providerKindLabels[option.kind]}
                line={option.line}
              />
            </li>
          ))}
        </ul>
      </nav>
    </>
  );
}

/**
 * `/settings/ai/providers/new/<type>`: create a credential at the provider, enter it with the provider's settings, then Save and test, which
 * adds the provider and lists its models with the credential. A failed test keeps the provider; its page states the outcome either way.
 */
export function ProviderSetupPage({ option }: { option: ProviderOption }) {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const id = useId();
  const label = providerKindLabels[option.kind];
  const compatible = option.kind === 'OpenAiCompatible';
  const bedrock = option.kind === 'Bedrock';
  const foundry = option.kind === 'Foundry';
  const vertex = option.kind === 'Vertex';
  const cloud = bedrock || foundry || vertex;
  const protocols = providerProtocols[option.kind];
  const [name, setName] = useState(label);
  const [baseUrl, setBaseUrl] = useState('');
  const [region, setRegion] = useState('');
  const [resource, setResource] = useState('');
  const [projectId, setProjectId] = useState('');
  const [location, setLocation] = useState('');
  const [protocol, setProtocol] = useState<BrowserAiProviderProtocol>(protocols[0]);
  const [credential, setCredential] = useState(() => emptyCredential(option.kind));
  const [attempted, setAttempted] = useState(false);
  const [testing, setTesting] = useState(false);
  const save = useMutation({
    mutationFn: async (input: BrowserAiProviderCredential) => {
      const settings = compatible
        ? { openAiCompatible: { baseUrl: baseUrl.trim() } }
        : bedrock
          ? { bedrock: { region: region.trim() } }
          : foundry
            ? { foundry: { resource: resource.trim() } }
            : vertex
              ? { vertex: { projectId: projectId.trim(), location: location.trim() } }
              : undefined;
      const created = await scope.run((signal) =>
        responseData(
          browserCreateAiProvider({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: {
              name: name.trim() || label,
              kind: option.kind,
              settings,
              protocol: protocols.length > 1 ? protocol : undefined,
              credential: input,
            },
          }),
        ),
      );
      setTesting(true);
      // The provider exists once created; a test that cannot run leaves it untested, and its page offers Test.
      const tested = await scope
        .run((signal) =>
          responseData(
            browserTestAiProvider({
              client: scope.client,
              signal,
              headers: scope.headers,
              path: { providerConnectionId: created.providerConnectionId },
            }),
          ),
        )
        .catch(() => undefined);
      return tested ?? created;
    },
    onSuccess: (provider) => {
      refreshAiSettings(scope);
      void navigate({
        to: '/settings/ai/providers/$providerId',
        params: { providerId: provider.providerConnectionId },
        replace: true,
        state: { providerAdded: provider.providerConnectionId },
      });
    },
    onSettled: () => setTesting(false),
  });
  const missingUrl = compatible && !baseUrl.trim();
  const missingRegion = bedrock && !region.trim();
  const missingResource = foundry && !resource.trim();
  const missingProject = vertex && !projectId.trim();
  const missingLocation = vertex && !location.trim();
  // A key file names its project, which fills an empty project ID.
  const changeCredential = (draft: CredentialDraft) => {
    setCredential(draft);
    const project = vertex && !projectId.trim() ? serviceAccountKey(draft.keyFile)?.projectId : undefined;
    if (project) setProjectId(project);
  };
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setAttempted(true);
    const input = credentialInput(credential);
    if (!input || missingUrl || missingRegion || missingResource || missingProject || missingLocation) return;
    save.mutate(input);
  };
  const unconfirmed = save.error instanceof NetworkError && save.error.unconfirmed;
  const failure = nameFailure(save.error);
  const trail = (
    <>
      {providersLink}
      <span aria-hidden="true"> / </span>
      <Link to="/settings/ai/providers/new" className="hover:underline">
        Add provider
      </Link>
    </>
  );
  const nameField = (
    <Field id={`${id}-name`} label="Name" hint="Shown in profiles." error={failure.name}>
      <Input
        id={`${id}-name`}
        value={name}
        onChange={(event) => setName(event.target.value)}
        maxLength={200}
        autoComplete="off"
        aria-describedby={`${id}-name-hint`}
        aria-invalid={!!failure.name}
        className="max-w-[20rem]"
      />
    </Field>
  );
  const credentialFields = (
    <CredentialFields id={id} kind={option.kind} draft={credential} onChange={changeCredential} attempted={attempted} />
  );
  const saveStep = (number: number) => (
    <SetupStep
      number={number}
      title="Save and test"
      description={
        !listsModels(option.kind)
          ? 'Saving adds the provider, then checks the credential. The test spends no tokens.'
          : `Saving adds the provider, then lists its models with the ${bedrock ? 'credential' : 'key'}. The test spends no tokens.`
      }
    >
      {unconfirmed ? (
        <Callout tone="warning" alert title="We could not confirm this change.">
          The provider may have been added. Check{' '}
          <Link to="/settings/ai/providers" className="link">
            Providers
          </Link>{' '}
          before saving again. Your entries are kept.
        </Callout>
      ) : (
        failure.other != null && <Failure className="my-0" error={failure.other} title="The provider was not added" />
      )}
      <div className="flex flex-wrap gap-2">
        <WriteButton action={write} type="submit" disabled={save.isPending}>
          {save.isPending && <Loader2Icon className="animate-spin" aria-hidden="true" />}
          {!save.isPending ? 'Save and test' : testing ? 'Testing…' : 'Saving…'}
        </WriteButton>
        <Button asChild variant="outline">
          <Link to="/settings/ai/providers">Cancel</Link>
        </Button>
      </div>
    </SetupStep>
  );
  return (
    <div className="max-w-3xl">
      <PageTitle title={label} page={`${label} · Add provider`} trail={trail} icon={<ProviderIcon kind={option.kind} />}>
        {compatible ? (
          'Your own endpoint'
        ) : bedrock ? (
          'Your AWS account'
        ) : foundry ? (
          'Your Azure subscription'
        ) : vertex ? (
          'Your Google Cloud project'
        ) : (
          <span className="font-mono text-code">{providerEndpoints[option.kind]}</span>
        )}
      </PageTitle>
      <form noValidate onSubmit={submit} aria-label={`Add ${label} provider`} aria-busy={save.isPending} className="grid gap-8">
        <SetupStep
          number={1}
          title={cloud ? 'Create a credential' : 'Create an API key'}
          description={
            compatible
              ? 'Use a key your endpoint accepts. Endpoints without keys accept any value.'
              : bedrock
                ? 'Create a Bedrock API key, or an access key of an IAM user that may call and list Bedrock models.'
                : vertex
                  ? 'Create a JSON key for a service account with the Vertex AI User role in the project. Enable the Claude models you use in Model Garden.'
                  : foundry
                    ? 'Copy the resource’s API key, or register an application with the Cognitive Services User role on the resource. Claude Mythos models accept only an application.'
                    : undefined
          }
        >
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
        {cloud ? (
          <>
            <SetupStep number={2} title="Choose the models">
              <div className="grid gap-4">
                {nameField}
                {foundry ? (
                  <Field
                    id={`${id}-resource`}
                    label="Resource"
                    hint="The name at the start of the resource’s endpoint, for example contoso-ai in contoso-ai.openai.azure.com."
                    error={attempted && missingResource ? 'Enter the resource name.' : undefined}
                  >
                    <Input
                      id={`${id}-resource`}
                      value={resource}
                      onChange={(event) => setResource(event.target.value)}
                      spellCheck={false}
                      autoComplete="off"
                      className="max-w-[20rem] font-mono text-code"
                      aria-describedby={`${id}-resource-hint`}
                      aria-invalid={attempted && missingResource}
                    />
                  </Field>
                ) : vertex ? (
                  <>
                    <Field
                      id={`${id}-project`}
                      label="Project ID"
                      hint="The ID of the Google Cloud project, for example my-project. The key file fills it in."
                      error={attempted && missingProject ? 'Enter the project ID.' : undefined}
                    >
                      <Input
                        id={`${id}-project`}
                        value={projectId}
                        onChange={(event) => setProjectId(event.target.value)}
                        spellCheck={false}
                        autoComplete="off"
                        className="max-w-[20rem] font-mono text-code"
                        aria-describedby={`${id}-project-hint`}
                        aria-invalid={attempted && missingProject}
                      />
                    </Field>
                    <Field
                      id={`${id}-location`}
                      label="Location"
                      hint="Where the models run, for example us-central1, or global."
                      error={attempted && missingLocation ? 'Enter the location.' : undefined}
                    >
                      <Input
                        id={`${id}-location`}
                        value={location}
                        onChange={(event) => setLocation(event.target.value)}
                        spellCheck={false}
                        autoComplete="off"
                        className="max-w-[20rem] font-mono text-code"
                        aria-describedby={`${id}-location-hint`}
                        aria-invalid={attempted && missingLocation}
                      />
                    </Field>
                  </>
                ) : (
                  <Field
                    id={`${id}-region`}
                    label="Region"
                    hint="The AWS Region whose models the provider uses, for example us-east-1."
                    error={attempted && missingRegion ? 'Enter the Region.' : undefined}
                  >
                    <Input
                      id={`${id}-region`}
                      value={region}
                      onChange={(event) => setRegion(event.target.value)}
                      spellCheck={false}
                      autoComplete="off"
                      className="max-w-[20rem] font-mono text-code"
                      aria-describedby={`${id}-region-hint`}
                      aria-invalid={attempted && missingRegion}
                    />
                  </Field>
                )}
                <ProtocolChoice id={id} protocols={protocols} value={protocol} onChange={setProtocol} />
              </div>
            </SetupStep>
            <SetupStep number={3} title="Enter the credential">
              <div className="grid gap-4">{credentialFields}</div>
            </SetupStep>
            {saveStep(4)}
          </>
        ) : (
          <>
            <SetupStep number={2} title="Enter the key">
              <div className="grid gap-4">
                {nameField}
                {compatible && (
                  <Field
                    id={`${id}-url`}
                    label="Base URL"
                    hint="The address that ends before /chat/completions, for example https://llm.example.com/v1."
                    error={attempted && missingUrl ? 'Enter the base URL.' : undefined}
                  >
                    <Input
                      id={`${id}-url`}
                      type="url"
                      value={baseUrl}
                      onChange={(event) => setBaseUrl(event.target.value)}
                      spellCheck={false}
                      autoComplete="off"
                      className="max-w-[30rem] font-mono text-code"
                      aria-describedby={`${id}-url-hint`}
                      aria-invalid={attempted && missingUrl}
                    />
                  </Field>
                )}
                {credentialFields}
              </div>
            </SetupStep>
            {saveStep(3)}
          </>
        )}
      </form>
    </div>
  );
}

/** The kind of models a provider serves; a provider uses one, so other kinds need another provider. */
function ProtocolChoice({
  id,
  protocols,
  value,
  onChange,
}: {
  id: string;
  protocols: BrowserAiProviderProtocol[];
  value: BrowserAiProviderProtocol;
  onChange: (protocol: BrowserAiProviderProtocol) => void;
}) {
  return (
    <fieldset className="grid gap-2">
      <legend className="mb-1.5 font-medium">Models</legend>
      <RadioGroup value={value} onValueChange={(choice) => onChange(choice as BrowserAiProviderProtocol)} className="gap-3">
        {protocols.map((protocol) => (
          <div key={protocol} className="flex items-start gap-2">
            <RadioGroupItem id={`${id}-${protocol}`} value={protocol} className="mt-0.5" />
            <Label htmlFor={`${id}-${protocol}`} className="grid gap-0.5 font-normal">
              <span>{protocolLabels[protocol].label}</span>
              <span className="text-muted-foreground">{protocolLabels[protocol].hint}</span>
            </Label>
          </div>
        ))}
      </RadioGroup>
      <p className="text-muted-foreground">A provider uses one kind of model. Add another provider for the others.</p>
    </fieldset>
  );
}
