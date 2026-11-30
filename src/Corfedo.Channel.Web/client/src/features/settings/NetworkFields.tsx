import { useId } from 'react';
import { Label } from '@/components/ui/label';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { Textarea } from '@/components/ui/textarea';
import { networkEntries, validNetwork } from './networks';

/** An allowlist being edited: off, or the text of its entries. */
export type NetworkDraft = { restricted: boolean; text: string };

export const networkDraft = (networks?: readonly string[] | null): NetworkDraft => ({
  restricted: !!networks,
  text: (networks ?? []).join('\n'),
});

/** The list a draft saves (null for off), or the reason it cannot be saved. */
export function draftNetworks(draft: NetworkDraft, maximum: number): { networks: string[] | null; problem?: string } {
  if (!draft.restricted) return { networks: null };
  const entries = networkEntries(draft.text);
  const invalid = entries.find((entry) => !validNetwork(entry));
  if (entries.length === 0) return { networks: entries, problem: 'Enter at least one address or network.' };
  if (invalid) return { networks: entries, problem: `${invalid} is not an address or a network such as 203.0.113.0/24.` };
  if (entries.length > maximum) return { networks: entries, problem: `Enter at most ${maximum} addresses or networks.` };
  return { networks: entries };
}

/** Any network, or only the listed ones, one address or network per line. */
export function NetworkFields({
  draft,
  onChange,
  anyLabel,
  maximum,
  problem,
}: {
  draft: NetworkDraft;
  onChange: (draft: NetworkDraft) => void;
  anyLabel: string;
  maximum: number;
  problem?: string;
}) {
  const id = useId();
  return (
    <div className="grid gap-3">
      <RadioGroup
        value={draft.restricted ? 'only' : 'any'}
        onValueChange={(value) => onChange({ ...draft, restricted: value === 'only' })}
        aria-label="Allowed networks"
        className="gap-2"
      >
        <Label className="flex cursor-pointer items-center gap-2.5 font-normal">
          <RadioGroupItem value="any" />
          {anyLabel}
        </Label>
        <Label className="flex cursor-pointer items-center gap-2.5 font-normal">
          <RadioGroupItem value="only" />
          Only these networks
        </Label>
      </RadioGroup>
      {draft.restricted && (
        <div className="ml-6.5 grid max-w-md gap-1.5">
          <Label htmlFor={`${id}-entries`} className="sr-only">
            Addresses and networks
          </Label>
          <Textarea
            id={`${id}-entries`}
            value={draft.text}
            onChange={(event) => onChange({ ...draft, text: event.target.value })}
            rows={5}
            spellCheck={false}
            autoComplete="off"
            className="font-mono text-code"
            placeholder={'203.0.113.0/24\n2001:db8::/32'}
            aria-invalid={!!problem}
            aria-describedby={`${id}-hint`}
          />
          <p id={`${id}-hint`} className="text-muted-foreground">
            One IPv4 or IPv6 address or network per line, at most {maximum}.
          </p>
          {problem && (
            <p role="alert" className="text-danger">
              {problem}
            </p>
          )}
        </div>
      )}
    </div>
  );
}
