import { useId } from 'react';
import { Link } from '@tanstack/react-router';
import type { BrowserAiProfileAvailability, BrowserAiProvider } from '../../api/generated';
import { Callout } from '../../components/Primitives';
import { MultiSelect, useDirectorySource, type Choice } from '../access/Selection';
import { defaultLimitsText, modelsWithoutLimits, providerKindLabels, unlistedModels } from './model';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { cn } from '@/lib/utils';

/** A provider by name, with its kind where the name does not say it and "disabled" while it is off. */
export function providerLabel(provider: BrowserAiProvider) {
  const kind = providerKindLabels[provider.kind];
  const facts = [provider.name === kind ? undefined : kind, provider.enabled ? undefined : 'disabled'].filter(Boolean);
  return facts.length ? `${provider.name} (${facts.join(', ')})` : provider.name;
}

/** The provider select. */
export function ProviderSelect({
  id,
  providers,
  value,
  onChange,
}: {
  id: string;
  providers: BrowserAiProvider[];
  value: string;
  onChange: (value: string) => void;
}) {
  return (
    <NativeSelect id={id} className="min-w-64" value={value} onChange={(event) => onChange(event.target.value)}>
      {providers.map((item) => (
        <NativeSelectOption key={item.providerConnectionId} value={item.providerConnectionId}>
          {providerLabel(item)}
        </NativeSelectOption>
      ))}
    </NativeSelect>
  );
}

/** How to enter a model of the provider: one it listed, or its ID. */
export function modelHint(provider: BrowserAiProvider | undefined) {
  return provider?.modelsListedAt
    ? 'Choose a model the provider listed, or enter its ID.'
    : (provider && unlistedModels[provider.kind]?.hint) || 'Enter the model ID. Test the provider to list its models.';
}

/** A model ID field that offers the models the provider listed; its help is `${id}-hint`. */
export function ModelInput({
  id,
  provider,
  value,
  invalid,
  className,
  onChange,
}: {
  id: string;
  provider?: BrowserAiProvider;
  value: string;
  invalid?: boolean;
  className?: string;
  onChange: (value: string) => void;
}) {
  return (
    <>
      <Input
        id={id}
        value={value}
        onChange={(event) => onChange(event.target.value)}
        list={`${id}-models`}
        spellCheck={false}
        autoComplete="off"
        className={cn('font-mono text-code', className)}
        aria-describedby={`${id}-hint`}
        aria-invalid={invalid}
      />
      <datalist id={`${id}-models`}>
        {provider?.models.map((model) => (
          <option key={model} value={model} />
        ))}
      </datalist>
    </>
  );
}

/** A note naming the chosen models the provider has no limits for, with the limits Corfedo assumes and a link to set them. */
export function UnknownLimits({ provider, models, className }: { provider?: BrowserAiProvider; models: string[]; className?: string }) {
  const unknown = modelsWithoutLimits(provider, models);
  if (!provider || unknown.length === 0) return null;
  return (
    <Callout tone="warning" className={className}>
      Corfedo does not know the limits of <span className="font-mono text-code">{unknown.join(', ')}</span>, so it assumes{' '}
      {defaultLimitsText}.{' '}
      <Link to="/settings/ai/providers/$providerId" params={{ providerId: provider.providerConnectionId }} className="link">
        Set the limits on {provider.name}
      </Link>
      .
    </Callout>
  );
}

/** Who may choose a profile: all members, or the members of the chosen groups. */
export function AvailabilityFields({
  availability,
  groups,
  onAvailability,
  onGroups,
}: {
  availability: BrowserAiProfileAvailability;
  groups: Choice[];
  onAvailability: (value: BrowserAiProfileAvailability) => void;
  onGroups: (value: Choice[]) => void;
}) {
  const id = useId();
  const directory = useDirectorySource(['Group']);
  return (
    <>
      <RadioGroup
        value={availability}
        onValueChange={(value) => onAvailability(value as BrowserAiProfileAvailability)}
        aria-label="Available to"
        className="gap-2"
      >
        <div className="flex items-center gap-2">
          <RadioGroupItem id={`${id}-all`} value="AllMembers" />
          <Label htmlFor={`${id}-all`} className="font-normal">
            All members
          </Label>
        </div>
        <div className="flex items-center gap-2">
          <RadioGroupItem id={`${id}-groups`} value="Groups" />
          <Label htmlFor={`${id}-groups`} className="font-normal">
            Members of selected groups
          </Label>
        </div>
      </RadioGroup>
      {availability === 'Groups' && <MultiSelect label="Groups" source={directory} value={groups} onChange={onGroups} />}
    </>
  );
}
