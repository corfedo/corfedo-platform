import type { ReactNode } from 'react';
import {
  BanIcon,
  BotIcon,
  CheckIcon,
  CircleDashedIcon,
  CpuIcon,
  GaugeIcon,
  HourglassIcon,
  InfoIcon,
  LayersIcon,
  Loader2Icon,
  LockIcon,
  PlayIcon,
  TriangleAlertIcon,
  XIcon,
  ZapIcon,
  type LucideIcon,
} from 'lucide-react';
import type {
  BrowserAgentRunOutcome,
  BrowserTraceLevel,
  BrowserTraceNode,
  BrowserTraceNodeKind,
  BrowserTraceStatus,
} from '../../api/generated';
import { toolIcon } from '../ai/tools';
import { hasLevel, statusView, type StatusTone, type StatusView } from './model';
import { Badge } from '@/components/ui/badge';
import { cn } from '@/lib/utils';

const icons: Record<StatusView['icon'], ReactNode> = {
  queued: <CircleDashedIcon />,
  running: <Loader2Icon className="animate-spin motion-reduce:animate-none" />,
  waiting: <HourglassIcon />,
  done: <CheckIcon />,
  limited: <GaugeIcon />,
  failed: <XIcon />,
  cancelled: <BanIcon />,
  interrupted: <ZapIcon />,
};
const kindIcons: Record<Exclude<BrowserTraceNodeKind, 'tool'>, LucideIcon> = {
  run: PlayIcon,
  agent: BotIcon,
  attempt: LayersIcon,
  model_call: CpuIcon,
  wait: HourglassIcon,
};

/** A trace node's icon: a tool call has its tool's icon, and a delegation shown with the subagent it started has the agent's. */
export const nodeIcon = (node: BrowserTraceNode, subagent?: BrowserTraceNode): LucideIcon =>
  subagent ? BotIcon : node.kind === 'tool' ? toolIcon(node.name) : kindIcons[node.kind];

const variants: Record<StatusTone, 'default' | 'info' | 'success' | 'warning' | 'danger'> = {
  neutral: 'default',
  info: 'info',
  success: 'success',
  warning: 'warning',
  danger: 'danger',
};
const tones: Record<StatusTone, string> = {
  neutral: 'text-muted-foreground',
  info: 'text-info',
  success: 'text-success',
  warning: 'text-warning',
  danger: 'text-danger',
};

/** A run's or node's status as a badge with icon and label. */
export function StatusBadge({ status, outcome }: { status: BrowserTraceStatus; outcome?: BrowserAgentRunOutcome | null }) {
  const view = statusView(status, outcome);
  return (
    <Badge variant={variants[view.tone]}>
      {icons[view.icon]}
      {view.label}
    </Badge>
  );
}

/**
 * A tree row's status: a colored icon and the label, or `extra` such as a result count. Completed shows only the icon, and `compact` keeps
 * only the icon of every status inside a container narrower than 32rem; the label stays for assistive technology.
 */
export function StatusText({ status, extra, compact }: { status: BrowserTraceStatus; extra?: ReactNode; compact?: boolean }) {
  const view = statusView(status);
  const iconOnly = !extra && (view.icon === 'done' ? 'sr-only' : compact && '@max-lg:sr-only');
  return (
    <span
      className={cn('inline-flex items-center gap-1 text-xs [&>svg]:size-3.5', tones[view.tone])}
      title={iconOnly ? view.label : undefined}
    >
      {icons[view.icon]}
      <span className={cn('text-foreground', iconOnly)}>{extra ?? view.label}</span>
    </span>
  );
}

/** The forbidden state of the runs pages. */
export function NoRunAccess() {
  return (
    <p className="flex items-center gap-2 py-3 text-muted-foreground">
      <LockIcon className="size-4 shrink-0" aria-hidden="true" />
      You do not have access to AI traces.
    </p>
  );
}

/** One callout under a header, for a condition that holds for the whole view. */
export function Callout({ children }: { children: ReactNode }) {
  return (
    <div role="status" className="mb-4 flex items-center gap-2 rounded-lg bg-warning-container px-3 py-2 text-warning">
      <TriangleAlertIcon className="size-4 shrink-0" aria-hidden="true" />
      <span className="text-foreground">{children}</span>
    </div>
  );
}

/** The note on the Settings AI traces pages that they show other members' runs with administrator access. */
export function AdministratorNote({ children }: { children: ReactNode }) {
  return (
    <p role="note" className="mb-4 flex items-start gap-2 rounded-lg bg-info-container px-3 py-2">
      <InfoIcon className="mt-0.5 size-4 shrink-0 text-info" aria-hidden="true" />
      <span>{children}</span>
    </p>
  );
}

/** Whether these levels show what is audited on another member's run: Content or System prompt. */
export const revealsContent = (levels: readonly BrowserTraceLevel[] | undefined) =>
  hasLevel(levels, 'content') || hasLevel(levels, 'system_prompt');
