import { useRef } from 'react';
import { FileKeyIcon } from 'lucide-react';
import type {
  BrowserAiGoogleServiceAccountKeyCredential,
  BrowserAiProviderCredential,
  BrowserAiProviderCredentialType,
  BrowserAiProviderKind,
} from '../../api/generated';
import { Field } from '../connect/ApiKeyForm';
import { credentialTypeLabels, providerCredentialTypes } from './model';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';

/** A credential being entered: its type and the fields of every type, so switching type keeps what was typed. A key file is kept as its text. */
export type CredentialDraft = {
  type: BrowserAiProviderCredentialType;
  key: string;
  accessKeyId: string;
  secretAccessKey: string;
  tenantId: string;
  clientId: string;
  clientSecret: string;
  keyFile: string;
};

export const emptyCredential = (kind: BrowserAiProviderKind): CredentialDraft => ({
  type: providerCredentialTypes[kind][0],
  key: '',
  accessKeyId: '',
  secretAccessKey: '',
  tenantId: '',
  clientId: '',
  clientSecret: '',
  keyFile: '',
});

/** The fields of a Google service account's JSON key file and its project, or undefined when the text is not such a file. */
export function serviceAccountKey(text: string): (BrowserAiGoogleServiceAccountKeyCredential & { projectId?: string }) | undefined {
  let file: unknown;
  try {
    file = JSON.parse(text);
  } catch {
    return undefined;
  }
  if (typeof file !== 'object' || file === null) return undefined;
  const {
    type,
    client_email: clientEmail,
    private_key_id: privateKeyId,
    private_key: privateKey,
    project_id: projectId,
  } = file as Record<string, unknown>;
  if (type !== 'service_account' || typeof clientEmail !== 'string' || typeof privateKeyId !== 'string' || typeof privateKey !== 'string')
    return undefined;
  return { clientEmail, privateKeyId, privateKey, projectId: typeof projectId === 'string' ? projectId : undefined };
}

/** The credential to send, or undefined while a field of its type is empty. */
export function credentialInput(draft: CredentialDraft): BrowserAiProviderCredential | undefined {
  if (draft.type === 'ApiKey') return draft.key.trim() ? { apiKey: { key: draft.key.trim() } } : undefined;
  if (draft.type === 'GoogleServiceAccountKey') {
    const key = serviceAccountKey(draft.keyFile);
    return key && { googleServiceAccountKey: { clientEmail: key.clientEmail, privateKeyId: key.privateKeyId, privateKey: key.privateKey } };
  }
  if (draft.type === 'AzureServicePrincipal') {
    const [tenantId, clientId, clientSecret] = [draft.tenantId.trim(), draft.clientId.trim(), draft.clientSecret.trim()];
    return tenantId && clientId && clientSecret ? { azureServicePrincipal: { tenantId, clientId, clientSecret } } : undefined;
  }
  return draft.accessKeyId.trim() && draft.secretAccessKey.trim()
    ? { awsAccessKey: { accessKeyId: draft.accessKeyId.trim(), secretAccessKey: draft.secretAccessKey.trim() } }
    : undefined;
}

const hint = 'Kept encrypted and never shown again.';

/** The credential's fields, with a choice of type when the provider accepts several. Errors show once saving was attempted. */
export function CredentialFields({
  id,
  kind,
  draft,
  onChange,
  attempted,
}: {
  id: string;
  kind: BrowserAiProviderKind;
  draft: CredentialDraft;
  onChange: (draft: CredentialDraft) => void;
  attempted: boolean;
}) {
  const types = providerCredentialTypes[kind];
  const missing = (value: string) => attempted && !value.trim();
  const set = (change: Partial<CredentialDraft>) => onChange({ ...draft, ...change });
  const file = useRef<HTMLInputElement>(null);
  const chosen = serviceAccountKey(draft.keyFile);
  const keyFileError =
    draft.keyFile && !chosen
      ? 'This file is not a service account key. Choose the JSON key file.'
      : attempted && !chosen
        ? 'Choose the key file.'
        : undefined;
  return (
    <>
      {types.length > 1 && (
        <RadioGroup
          value={draft.type}
          onValueChange={(value) => set({ type: value as BrowserAiProviderCredentialType })}
          aria-label="Credential"
          className="flex flex-wrap gap-x-6 gap-y-2"
        >
          {types.map((type) => (
            <div key={type} className="flex items-center gap-2">
              <RadioGroupItem id={`${id}-${type}`} value={type} />
              <Label htmlFor={`${id}-${type}`} className="font-normal">
                {credentialTypeLabels[type]}
              </Label>
            </div>
          ))}
        </RadioGroup>
      )}
      {draft.type === 'ApiKey' ? (
        <Field id={`${id}-key`} label="API key" hint={hint} error={missing(draft.key) ? 'Enter the API key.' : undefined}>
          <Input
            id={`${id}-key`}
            type="password"
            value={draft.key}
            onChange={(event) => set({ key: event.target.value })}
            autoComplete="off"
            spellCheck={false}
            className="max-w-[30rem]"
            aria-describedby={`${id}-key-hint`}
            aria-invalid={missing(draft.key)}
          />
        </Field>
      ) : draft.type === 'GoogleServiceAccountKey' ? (
        <Field id={`${id}-key-file`} label="Key file" hint={hint} error={keyFileError}>
          <div className="flex flex-wrap items-center gap-3">
            {/* The button opens the hidden file input, so the field has one focus stop that carries its label, hint and error. */}
            <input
              ref={file}
              type="file"
              accept=".json,application/json"
              className="sr-only"
              tabIndex={-1}
              aria-hidden="true"
              onChange={(event) => void event.target.files?.[0]?.text().then((keyFile) => set({ keyFile }))}
            />
            <Button
              id={`${id}-key-file`}
              type="button"
              variant="outline"
              onClick={() => file.current?.click()}
              aria-describedby={chosen ? `${id}-key-file-chosen ${id}-key-file-hint` : `${id}-key-file-hint`}
              aria-invalid={!!keyFileError}
            >
              <FileKeyIcon aria-hidden="true" />
              {chosen ? 'Choose another file' : 'Choose key file'}
            </Button>
            {chosen && (
              <span id={`${id}-key-file-chosen`} className="break-all text-muted-foreground">
                <span className="font-mono text-code">{chosen.clientEmail}</span>, key{' '}
                <span className="font-mono text-code">{chosen.privateKeyId.slice(0, 8)}</span>
              </span>
            )}
          </div>
        </Field>
      ) : draft.type === 'AzureServicePrincipal' ? (
        <>
          <Field
            id={`${id}-tenant`}
            label="Directory (tenant) ID"
            error={missing(draft.tenantId) ? 'Enter the directory (tenant) ID.' : undefined}
          >
            <Input
              id={`${id}-tenant`}
              value={draft.tenantId}
              onChange={(event) => set({ tenantId: event.target.value })}
              autoComplete="off"
              spellCheck={false}
              className="max-w-[30rem] font-mono text-code"
              aria-invalid={missing(draft.tenantId)}
            />
          </Field>
          <Field
            id={`${id}-client`}
            label="Application (client) ID"
            error={missing(draft.clientId) ? 'Enter the application (client) ID.' : undefined}
          >
            <Input
              id={`${id}-client`}
              value={draft.clientId}
              onChange={(event) => set({ clientId: event.target.value })}
              autoComplete="off"
              spellCheck={false}
              className="max-w-[30rem] font-mono text-code"
              aria-invalid={missing(draft.clientId)}
            />
          </Field>
          <Field
            id={`${id}-client-secret`}
            label="Client secret"
            hint={hint}
            error={missing(draft.clientSecret) ? 'Enter the client secret.' : undefined}
          >
            <Input
              id={`${id}-client-secret`}
              type="password"
              value={draft.clientSecret}
              onChange={(event) => set({ clientSecret: event.target.value })}
              autoComplete="off"
              spellCheck={false}
              className="max-w-[30rem]"
              aria-describedby={`${id}-client-secret-hint`}
              aria-invalid={missing(draft.clientSecret)}
            />
          </Field>
        </>
      ) : (
        <>
          <Field
            id={`${id}-access-key-id`}
            label="Access key ID"
            error={missing(draft.accessKeyId) ? 'Enter the access key ID.' : undefined}
          >
            <Input
              id={`${id}-access-key-id`}
              value={draft.accessKeyId}
              onChange={(event) => set({ accessKeyId: event.target.value })}
              autoComplete="off"
              spellCheck={false}
              className="max-w-[30rem] font-mono text-code"
              aria-invalid={missing(draft.accessKeyId)}
            />
          </Field>
          <Field
            id={`${id}-secret`}
            label="Secret access key"
            hint={hint}
            error={missing(draft.secretAccessKey) ? 'Enter the secret access key.' : undefined}
          >
            <Input
              id={`${id}-secret`}
              type="password"
              value={draft.secretAccessKey}
              onChange={(event) => set({ secretAccessKey: event.target.value })}
              autoComplete="off"
              spellCheck={false}
              className="max-w-[30rem]"
              aria-describedby={`${id}-secret-hint`}
              aria-invalid={missing(draft.secretAccessKey)}
            />
          </Field>
        </>
      )}
    </>
  );
}
