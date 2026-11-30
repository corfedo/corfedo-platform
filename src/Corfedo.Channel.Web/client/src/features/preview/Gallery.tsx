import { useState, type ReactNode } from 'react';
import { useParams } from '@tanstack/react-router';
import { CheckCircle2Icon, ClockIcon, PlugIcon, PlusIcon, Trash2Icon, TriangleAlertIcon, XCircleIcon } from 'lucide-react';
import { Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { TableSkeleton, type Column } from '../../components/corfedo/DataTable';
import { ConversationSkeleton, DetailSkeleton, LinesSkeleton, RowListSkeleton } from '../../components/corfedo/Skeletons';
import { ChannelLink, ChannelList } from '../../components/corfedo/ChannelList';
import { SegmentedControl } from '../../components/corfedo/SegmentedControl';
import { CodeSnippet } from '../../components/corfedo/CodeSnippet';
import { EvidenceChip, SourcePath } from '../../components/corfedo/Evidence';
import { NotAvailableBadge, NotAvailableYet } from '../../components/corfedo/NotAvailableYet';
import { SetupStep } from '../../components/corfedo/SetupSteps';
import { ApiKeyForm } from '../connect/ApiKeyForm';
import { mcpClients } from '../connect/channels';
import { evidence, keyPolicy } from './fixtures';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Switch } from '@/components/ui/switch';

const swatches = [
  ['background', 'bg-background'],
  ['sidebar', 'bg-sidebar'],
  ['card', 'bg-card'],
  ['muted', 'bg-muted'],
  ['accent', 'bg-accent'],
  ['selected', 'bg-selected'],
  ['primary', 'bg-primary'],
  ['evidence', 'bg-evidence'],
  ['border', 'bg-border'],
  ['input', 'bg-input'],
  ['success', 'bg-success'],
  ['warning', 'bg-warning'],
  ['danger', 'bg-danger'],
  ['info', 'bg-info'],
];

const skeletonColumns: Column<unknown>[] = [
  { header: 'State', primary: true, cell: () => null },
  { header: 'Commit', type: 'mono', width: '8rem', cell: () => null },
  { header: 'Requested', type: 'date', width: '8rem', cell: () => null },
  { header: 'Index size', type: 'number', width: '7rem', cell: () => null },
];

function Row({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="grid gap-3 border-t py-4 first:border-t-0 first:pt-0 md:grid-cols-[10rem_minmax(0,1fr)]">
      <p className="text-xs text-muted-foreground">{label}</p>
      <div className="flex min-w-0 flex-wrap items-center gap-3">{children}</div>
    </div>
  );
}

/** Component gallery for design review: theme roles, primitives, states and the Corfedo components. */
export function Gallery() {
  const [client, setClient] = useState('claude-code');
  return (
    <div className="mx-auto w-full max-w-5xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">
      <PageTitle title="Design system">Theme roles, components and states. Switch the theme from the account menu.</PageTitle>
      <Section title="Colour roles">
        <div className="grid grid-cols-[repeat(auto-fill,minmax(7rem,1fr))] gap-3">
          {swatches.map(([name, background]) => (
            <div key={name} className="grid gap-1.5">
              <div className={`h-10 rounded-md border ${background}`} />
              <span className="font-mono text-xs">{name}</span>
            </div>
          ))}
        </div>
      </Section>
      <Section title="Type">
        <Row label="Landing, 24/32">
          <p className="text-2xl font-semibold">What do you want to understand?</p>
        </Row>
        <Row label="Page title, 20/28">
          <p className="text-xl font-semibold">Connect</p>
        </Row>
        <Row label="Section, 16/24">
          <p className="text-base font-semibold">Sign-in connections</p>
        </Row>
        <Row label="Conversation, 16/28">
          <p className="max-w-[75ch] text-base leading-7">Answers point to evidence at an exact revision.</p>
        </Row>
        <Row label="UI, 14/20">
          <p>Repositories you can access in this workspace.</p>
        </Row>
        <Row label="Caption, 12/16">
          <p className="text-xs text-muted-foreground">Expires 12 Jan 2027</p>
        </Row>
        <Row label="Code, 13/20">
          <code className="font-mono text-code">DiscountPolicy.Evaluate(cart, customer)</code>
        </Row>
        <Row label="Path">
          <SourcePath repository="acme/pricing-core" path="src/Pricing/DiscountPolicy.cs" lines={[42, 50]} />
        </Row>
      </Section>
      <Section title="Actions">
        <Row label="Variants">
          <Button>
            <PlusIcon />
            Create API key
          </Button>
          <Button variant="outline">Cancel</Button>
          <Button variant="ghost">Ghost</Button>
          <Button variant="destructive">
            <Trash2Icon />
            Revoke
          </Button>
          <Button variant="destructive-ghost">Revoke</Button>
          <Button variant="link">Link</Button>
        </Row>
        <Row label="Sizes">
          <Button size="lg">Large 40</Button>
          <Button>Default 32</Button>
          <Button size="sm">Small 28</Button>
          <Button size="icon" variant="outline" aria-label="Add">
            <PlusIcon />
          </Button>
          <Button size="icon-sm" variant="ghost" aria-label="Add">
            <PlusIcon />
          </Button>
        </Row>
        <Row label="States">
          <Button disabled>Disabled</Button>
          <Button disabled aria-busy>
            Creating key…
          </Button>
        </Row>
        <Row label="Segmented control">
          <SegmentedControl
            label="Client"
            value={client}
            onValueChange={setClient}
            options={[
              { value: 'claude-code', label: 'Claude Code' },
              { value: 'cursor', label: 'Cursor' },
              { value: 'codex', label: 'Codex' },
            ]}
          />
        </Row>
        <Row label="Segments with marks">
          <SegmentedControl label="Client with marks" value={client} onValueChange={setClient} options={mcpClients} />
        </Row>
      </Section>
      <Section title="Fields">
        <Row label="Text field">
          <div className="grid w-full max-w-[30rem] gap-1.5">
            <Label htmlFor="g-label">Label</Label>
            <Input id="g-label" placeholder="billing-worker CI" />
          </div>
        </Row>
        <Row label="Invalid">
          <div className="grid w-full max-w-[30rem] gap-1.5">
            <Label htmlFor="g-bad">Label</Label>
            <Input id="g-bad" aria-invalid defaultValue="" />
            <p className="text-sm text-danger">Enter a label so you can recognise this key later.</p>
          </div>
        </Row>
        <Row label="Switch">
          <label className="flex items-center gap-3">
            <Switch defaultChecked />
            Keep search history
          </label>
        </Row>
      </Section>
      <Section title="States">
        <Row label="Badges">
          <Badge variant="success">
            <CheckCircle2Icon />
            Searchable
          </Badge>
          <Badge variant="warning">
            <ClockIcon />
            Pending
          </Badge>
          <Badge variant="danger">
            <XCircleIcon />
            Failed
          </Badge>
          <Badge variant="info">
            <TriangleAlertIcon />
            Stale
          </Badge>
          <Badge>Revoked</Badge>
          <NotAvailableBadge />
        </Row>
        <Row label="Loading line">
          <Loading>Loading members…</Loading>
        </Row>
        <Row label="Table rows">
          <Loading className="w-full" skeleton={<TableSkeleton columns={skeletonColumns} rows={3} />}>
            Loading builds…
          </Loading>
        </Row>
        <Row label="Row list">
          <Loading className="w-full max-w-2xl" skeleton={<RowListSkeleton rows={3} />}>
            Loading settings…
          </Loading>
        </Row>
        <Row label="Detail section">
          <Loading className="w-full" skeleton={<DetailSkeleton tiles={4} facts={3} />}>
            Loading overview…
          </Loading>
        </Row>
        <Row label="Code lines">
          <Loading className="w-full max-w-2xl" skeleton={<LinesSkeleton lines={6} code />}>
            Loading file…
          </Loading>
        </Row>
        <Row label="Conversation">
          <Loading className="w-full max-w-2xl" skeleton={<ConversationSkeleton />}>
            Loading conversation…
          </Loading>
        </Row>
        <Row label="Failed">
          <Failure
            className="my-0 w-full"
            error={new Error('The request could not be completed. Please try again.')}
            retry={() => undefined}
          />
        </Row>
        <Row label="Not available">
          <NotAvailableYet>The Python SDK guide will appear here with its first release.</NotAvailableYet>
        </Row>
      </Section>
      <Section title="Code and evidence">
        <Row label="Snippet">
          <CodeSnippet
            className="w-full"
            title="Terminal"
            language="shell"
            code="claude mcp add --transport http corfedo https://corfedo.example/mcp"
          />
        </Row>
        <Row label="Citation">
          <p className="text-base">
            Defined in <EvidenceChip repository={evidence[0].repository} path={evidence[0].path} lines={[evidence[0].lines]} /> and called
            from <EvidenceChip repository={evidence[1].repository} path={evidence[1].path} lines={[evidence[1].lines]} />.
          </p>
        </Row>
      </Section>
      <Section title="Lists and setup">
        <Row label="Row list">
          <div className="w-full">
            <ChannelList label="Example">
              <ChannelLink to="/connect" icon={<PlugIcon />} name="MCP" description="Connect Claude Code, Cursor and other MCP clients." />
            </ChannelList>
          </div>
        </Row>
        <Row label="Setup step">
          <div className="w-full">
            <SetupStep number={1} title="Add Corfedo" description="Run in the project where you use Claude Code.">
              <CodeSnippet title="Terminal" language="shell" code="claude mcp add --transport http corfedo https://corfedo.example/mcp" />
            </SetupStep>
          </div>
        </Row>
      </Section>
      <Section title="API key form">
        <div className="rounded-lg border bg-card p-4">
          <ApiKeyForm policy={keyPolicy} aiAvailable submitting={false} onSubmit={() => undefined} onCancel={() => undefined} />
        </div>
      </Section>
    </div>
  );
}
