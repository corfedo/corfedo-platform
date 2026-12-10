import { useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import {
  BookOpenIcon,
  InfoIcon,
  MailIcon,
  PlusIcon,
  SearchCodeIcon,
  ShieldCheckIcon,
  SlidersHorizontalIcon,
  type LucideIcon,
} from 'lucide-react';
import { useSecurityScope } from '../app/context';
import { summaryQuery } from '../features/repositories/data/queries';
import { reach } from '../features/repositories/model';
import { demoLinks } from './demo';
import { DemoAnalytics, openPrivacyChoices } from './ConsentCard';
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover';
import { cn } from '@/lib/utils';

const item = 'inline-flex items-center gap-1.5 font-medium';

/** A banner item's content: an icon and an underlined label. */
function Label({ icon: Icon, children }: { icon: LucideIcon; children: ReactNode }) {
  return (
    <>
      <Icon aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
      <span className="link">{children}</span>
    </>
  );
}

/** The demo's searchable repositories as the text before "open-source", empty until the count is known. */
function useRepositoryCount() {
  const summary = useQuery(summaryQuery(useSecurityScope())).data;
  const searchable = summary ? reach(summary).searchable : 0;
  return searchable > 0 ? `${searchable.toLocaleString('en-US')} ` : '';
}

/**
 * Says on every page what Corfedo is and that the workspace is its public demo, with "About this demo", links to the documentation
 * and to contact, and the analytics choice, and runs the demo's analytics. A banner too narrow to hold all of them on one line leaves
 * out the documentation and contact links, which "About this demo" also holds. The analytics' consent card is fixed to the window, so
 * it stays outside the banner's container.
 */
export function DemoBanner() {
  const count = useRepositoryCount();
  return (
    <>
      <div
        data-corfedo-demo
        className="@container flex shrink-0 flex-wrap items-center gap-x-5 gap-y-1 border-b bg-muted px-4 py-2 text-sm"
      >
        <p className="min-w-0 flex-1 basis-64">Corfedo demo: code search and AI answers across {count}open-source repositories.</p>
        <AboutDemo />
        <a href={demoLinks.docs} className={cn(item, '@max-[65rem]:hidden')}>
          <Label icon={BookOpenIcon}>Docs</Label>
        </a>
        <a href={demoLinks.contact} className={cn(item, '@max-[65rem]:hidden')}>
          <Label icon={MailIcon}>Contact us</Label>
        </a>
        <button type="button" onClick={openPrivacyChoices} className={item}>
          <Label icon={SlidersHorizontalIcon}>Privacy choices</Label>
        </button>
      </div>
      <DemoAnalytics />
    </>
  );
}

/** Where a visitor can start, with the icons the sidebar gives these pages. */
const starts = [
  { to: '/', icon: PlusIcon, label: 'Ask a question', gain: 'and get an answer with links to the code' },
  { to: '/search', icon: SearchCodeIcon, label: 'Search code', gain: 'in every repository at once' },
  { to: '/security', icon: ShieldCheckIcon, label: 'See vulnerable packages', gain: 'and the repositories that use them' },
] as const;

/** "About this demo": opens what Corfedo is, where to start and where to read more. */
function AboutDemo() {
  const [open, setOpen] = useState(false);
  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger className={item}>
        <Label icon={InfoIcon}>About this demo</Label>
      </PopoverTrigger>
      <PopoverContent
        data-corfedo-demo
        align="start"
        collisionPadding={16}
        aria-labelledby="about-demo-title"
        className="grid w-[min(24rem,calc(100vw-2rem))] gap-3 rounded-xl text-sm"
      >
        <AboutDemoContent onNavigate={() => setOpen(false)} />
      </PopoverContent>
    </Popover>
  );
}

export function AboutDemoContent({ onNavigate }: { onNavigate?: () => void }) {
  return (
    <>
      <h2 id="about-demo-title" className="text-base font-semibold">
        About this demo
      </h2>
      <p>Corfedo is self-hosted code search and AI answers across all your company’s repositories.</p>
      <ul className="grid gap-1.5">
        {starts.map(({ to, icon: Icon, label, gain }) => (
          <li key={to} className="flex items-start gap-2">
            <Icon aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-muted-foreground" />
            <span>
              <Link to={to} onClick={onNavigate} className="font-medium link">
                {label}
              </Link>{' '}
              <span className="text-muted-foreground">{gain}</span>
            </span>
          </li>
        ))}
      </ul>
      <div className="flex flex-wrap gap-x-4 gap-y-1">
        <a href={demoLinks.about} className="font-medium link">
          What is Corfedo?
        </a>
        <a href={demoLinks.selfHosting} className="font-medium link">
          Run it on your code
        </a>
        <a href={demoLinks.docs} className="font-medium link">
          Docs
        </a>
        <a href={demoLinks.contact} className="font-medium link">
          Contact us
        </a>
      </div>
    </>
  );
}
