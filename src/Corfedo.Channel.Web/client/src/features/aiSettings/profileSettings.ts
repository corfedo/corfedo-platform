import type {
  BrowserAiManagedProfile,
  BrowserAiProfileAvailability,
  BrowserAiProfileSettings,
  BrowserAiProvider,
} from '../../api/generated';
import type { Choice } from '../access/Selection';
import { profileTools } from '../ai/tools';
import { amountFormat, formatCount, parseAmount } from './model';

/** The number settings of a profile version. */
export type ProfileNumber =
  | 'modelCallBudget'
  | 'outputTokensPerCall'
  | 'toolCallsPerResponse'
  | 'runDeadlineSeconds'
  | 'scriptCallsPerRun'
  | 'maximumSubagentDepth'
  | 'maximumSubagentFanOut'
  | 'contextThresholdPercent';

/** A number setting: its label, bounds and default in the unit people edit; `scale` converts that unit (minutes) to the stored one (seconds). */
type NumberSetting = { label: string; hint?: string; min: number; max: number; initial: number; scale?: number };

export const profileNumbers: Record<ProfileNumber, NumberSetting> = {
  modelCallBudget: {
    label: 'Steps per answer',
    hint: 'How many times the model may be called for one answer.',
    min: 1,
    max: 500,
    initial: 40,
  },
  outputTokensPerCall: {
    label: 'Output tokens per step',
    hint: 'The longest reply the model may write in one step.',
    min: 1,
    max: 128_000,
    initial: 8192,
  },
  toolCallsPerResponse: { label: 'Tool calls per step', hint: 'How many tools the model may call at once.', min: 1, max: 64, initial: 16 },
  runDeadlineSeconds: { label: 'Time limit (minutes)', min: 1, max: 120, initial: 15, scale: 60 },
  scriptCallsPerRun: {
    label: 'Tool calls per answer',
    hint: 'How many tool calls all scripts of one answer may make together.',
    min: 1,
    max: 100_000,
    initial: 5000,
  },
  maximumSubagentDepth: {
    label: 'Depth',
    hint: 'How many levels of subagents may hand work on to their own subagents.',
    min: 1,
    max: 3,
    initial: 2,
  },
  maximumSubagentFanOut: {
    label: 'Subagents per step',
    hint: 'How many subagents the model may start at once.',
    min: 1,
    max: 16,
    initial: 4,
  },
  contextThresholdPercent: {
    label: 'Summarize at context use (%)',
    hint: 'Older steps are summarized once the context is this full.',
    min: 10,
    max: 90,
    initial: 50,
  },
};

/** The stop conditions of an answer, in the Limits section. */
export const stopLimits = ['modelCallBudget', 'outputTokensPerCall', 'toolCallsPerResponse', 'runDeadlineSeconds'] as const;

/** The switches of a profile, which are entries of its tool list: scripts, writing the conversation's files, and delegation. */
export const runScript = 'run_script',
  writeFiles = 'files',
  delegate = 'delegate';

/** The tools a profile chooses one by one, by the area of the workspace they read. */
export const toolAreas = [
  { name: 'Code', tools: ['search_code', 'find_usages', 'read_file', 'list_tree'] },
  { name: 'Dependencies', tools: ['list_dependencies', 'find_package'] },
  { name: 'Security', tools: ['list_security_findings', 'get_security_finding', 'list_advisories', 'get_advisory'] },
] as const;

const labels = new Map<string, string>(profileTools.map((tool) => [tool.name, tool.label]));
export const toolName = (name: string) => labels.get(name) ?? name;

/** The area tools; scripts call them, so a profile offers scripts only with at least one of them. */
const areaTools = new Set<string>(toolAreas.flatMap((area) => area.tools));

/** `tools` with `name` turned on or off, in the order of the run's tool list. */
export function withTool(tools: readonly string[], name: string, on: boolean): string[] {
  return profileTools.map((tool) => tool.name).filter((tool) => (tool === name ? on : tools.includes(tool)));
}

/** Whether the profile turns scripts on without a tool for them to call, so answers are not offered scripts. */
export const scriptsWithoutTools = (tools: readonly string[]) => tools.includes(runScript) && !tools.some((tool) => areaTools.has(tool));

/** The profile form's entries; number settings are text in the unit people edit. */
export type ProfileDraft = {
  name: string;
  description: string;
  providerConnectionId: string;
  model: string;
  subagentModel: string;
  instructions: string;
  tools: string[];
  numbers: Record<ProfileNumber, string>;
  costCap: string;
  availability: BrowserAiProfileAvailability;
  groups: Choice[];
};

const shown = (settings: BrowserAiProfileSettings | undefined, field: ProfileNumber) => {
  const value = settings?.[field],
    setting = profileNumbers[field];
  return value === undefined || value === null ? setting.initial : Math.round(Number(value) / (setting.scale ?? 1));
};

/** The form's entries for `profile`, or for a new profile: the first enabled provider, every tool and the default limits. */
export function draftOf(profile: BrowserAiManagedProfile | undefined, providers: BrowserAiProvider[]): ProfileDraft {
  const settings = profile?.settings;
  return {
    name: profile?.name ?? '',
    description: settings?.description ?? '',
    providerConnectionId:
      settings?.providerConnectionId ??
      providers.find((item) => item.enabled)?.providerConnectionId ??
      providers[0]?.providerConnectionId ??
      '',
    model: settings?.model ?? '',
    subagentModel: settings?.subagentModel ?? '',
    instructions: settings?.instructions ?? '',
    tools: settings ? [...settings.tools] : profileTools.map((tool) => tool.name),
    numbers: Object.fromEntries(
      (Object.keys(profileNumbers) as ProfileNumber[]).map((field) => [field, String(shown(settings, field))]),
    ) as Record<ProfileNumber, string>,
    costCap: settings?.costCap === undefined || settings.costCap === null ? '' : String(settings.costCap),
    availability: profile?.availability ?? 'AllMembers',
    groups: profile?.groups.map((group) => ({ id: group.groupId, name: group.name, kind: 'Group' as const })) ?? [],
  };
}

/** The number settings the form shows: those of a switched-off section are hidden. */
export function shownNumbers(tools: readonly string[]): ProfileNumber[] {
  return (Object.keys(profileNumbers) as ProfileNumber[]).filter((field) =>
    field === 'scriptCallsPerRun'
      ? tools.includes(runScript)
      : field === 'maximumSubagentDepth' || field === 'maximumSubagentFanOut'
        ? tools.includes(delegate)
        : true,
  );
}

const modelProblem = (model: string, label: string) => (/^[!-~]+$/.test(model) ? undefined : `Enter the ${label} ID without spaces.`);

/**
 * The settings the entries describe, or the first problem with them. A hidden entry never blocks a save: a hidden number that is not
 * valid keeps its default, and a hidden subagent model is kept for when delegation is turned on again only when it is valid.
 */
export function settingsOf(draft: ProfileDraft): BrowserAiProfileSettings | string {
  if (!draft.name.trim()) return 'Enter a name.';
  if (!draft.providerConnectionId) return 'Choose a provider.';
  const model = draft.model.trim(),
    subagentModel = draft.subagentModel.trim();
  const problem =
    modelProblem(model, 'model') ??
    (subagentModel && draft.tools.includes(delegate) ? modelProblem(subagentModel, 'subagent model') : undefined);
  if (problem) return problem;
  const visible = shownNumbers(draft.tools);
  const numbers = {} as Record<ProfileNumber, number>;
  for (const field of Object.keys(profileNumbers) as ProfileNumber[]) {
    const { label, min, max, initial, scale = 1 } = profileNumbers[field];
    const text = draft.numbers[field].trim(),
      value = Number(text);
    const valid = /^\d+$/.test(text) && value >= min && value <= max;
    if (!valid && visible.includes(field)) return `${label} is a whole number from ${formatCount(min)} to ${formatCount(max)}.`;
    numbers[field] = (valid ? value : initial) * scale;
  }
  const costCap = parseAmount(draft.costCap);
  if (costCap === undefined) return `Cost cap: ${amountFormat} Leave it empty for no cap.`;
  if (draft.availability === 'Groups' && draft.groups.length === 0)
    return 'Choose at least one group, or make the profile available to all members.';
  return {
    description: draft.description.trim(),
    providerConnectionId: draft.providerConnectionId,
    model,
    subagentModel: subagentModel && !modelProblem(subagentModel, 'subagent model') ? subagentModel : undefined,
    instructions: draft.instructions.trim() || undefined,
    tools: draft.tools,
    ...numbers,
    costCap: costCap ?? undefined,
  };
}
