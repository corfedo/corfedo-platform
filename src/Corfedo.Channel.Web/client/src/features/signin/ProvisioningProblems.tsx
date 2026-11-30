import { useId, useState } from 'react';
import { ChevronDownIcon } from 'lucide-react';
import type { BrowserScimDirectory, BrowserScimProblem } from '../../api/generated';
import { Section } from '../../components/Primitives';
import { CopyButton } from '../../components/corfedo/CodeSnippet';
import { cn } from '../../lib/utils';
import { providerOf } from '../access/managed';
import { lastRequest, occurrences, problemText } from './problems';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';

/**
 * The changes Corfedo refused that no later success has resolved, one per cause and user or group, most recently seen first: who, what
 * happened, what to change in the identity provider, how often and when, and the last request under Details.
 */
export function ProvisioningProblems({ directory }: { directory: BrowserScimDirectory }) {
  if (directory.problems.length === 0) return null;
  const provider = providerOf(directory);
  const generic = directory.preset === 'Generic';
  return (
    <Section
      title={`Problems ${provider} ran into (${directory.problems.length})`}
      className="mb-0"
      description={`Corfedo refused these changes. Fix them in ${provider} and ${generic ? 'it' : provider} sends them again.`}
    >
      <ul aria-label="Problems" className="divide-y border-y">
        {directory.problems.map((problem) => (
          <Problem
            key={`${problem.cause}:${problem.resourceKind}:${problem.resourceId ?? problem.subjectName ?? ''}`}
            problem={problem}
            directory={directory}
          />
        ))}
      </ul>
    </Section>
  );
}

function Problem({ problem, directory }: { problem: BrowserScimProblem; directory: BrowserScimDirectory }) {
  const [open, setOpen] = useState(false);
  const id = useId();
  const text = problemText(problem, directory.preset);
  const request = lastRequest(problem, directory.url);
  const status = `${problem.status}${problem.scimType ? ` ${problem.scimType}` : ''}`;
  const subject = problem.subjectName ?? problem.resourceId;
  return (
    <li className="grid gap-1 py-3">
      {subject && (
        <span className="flex min-w-0 flex-wrap items-baseline gap-x-2">
          <span className="text-muted-foreground">{problem.resourceKind}</span>
          <span className={cn('min-w-0 break-all font-medium', !problem.subjectName && 'font-mono text-code')}>{subject}</span>
        </span>
      )}
      <span className={cn(!subject && 'font-medium')}>{text.title}</span>
      <span className="text-muted-foreground">{text.hint}</span>
      <span className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1">
        <span className="text-muted-foreground">{occurrences(problem)}</span>
        <Button
          type="button"
          variant="ghost"
          size="sm"
          className="ml-auto"
          aria-expanded={open}
          aria-controls={open ? id : undefined}
          aria-label={`Details of ${subject ?? text.title}`}
          onClick={() => setOpen((value) => !value)}
        >
          Details
          <ChevronDownIcon className={cn('transition-transform duration-150', open && 'rotate-180')} aria-hidden="true" />
        </Button>
      </span>
      {open && (
        <div id={id} className="grid gap-1 rounded-md bg-muted px-3 py-2">
          <span className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1">
            <span className="min-w-0 break-all font-mono text-code">{request}</span>
            <Badge variant="outline">{status}</Badge>
          </span>
          <span className="text-muted-foreground">{problem.detail}</span>
          <CopyButton
            className="w-fit"
            label="Copy details"
            text={[`${problem.method} ${problem.path}`, status, problem.detail, `Last ${problem.lastAt}`].join('\n')}
          />
        </div>
      )}
    </li>
  );
}
