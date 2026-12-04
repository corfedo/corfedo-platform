import { useContext, useEffect, type PropsWithChildren, type ReactNode } from 'react';
import { AlertTriangleIcon, CheckCircle2Icon, InfoIcon, Loader2Icon, RotateCwIcon } from 'lucide-react';
import { ScopeContext } from '../app/context';
import { BrowserError, NetworkError, revisionChanged } from '../api/http';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';

/** A polite status line for loading and progress text. */
export function Status({ children, busy = true }: PropsWithChildren<{ busy?: boolean }>) {
  return (
    <p className="flex items-center gap-2 py-3 text-muted-foreground" role="status">
      {busy && <Loader2Icon className="size-4 animate-spin motion-reduce:animate-none" aria-hidden="true" />}
      {children}
    </p>
  );
}

/**
 * The first load of a section: hidden for 150 ms, so a load that finishes sooner goes straight to its content, then a polite status
 * line with a spinner, or `skeleton`, the shape of the content, with the line kept for screen readers
 * only. The section is marked busy. `immediate` shows it at once, continuing a loading state already
 * on screen.
 */
export function Loading({
  children,
  skeleton,
  immediate,
  className,
}: PropsWithChildren<{ skeleton?: ReactNode; immediate?: boolean; className?: string }>) {
  return (
    <div aria-busy="true" className={cn(!immediate && 'appear-late', className)}>
      {skeleton ? (
        <>
          <p role="status" className="sr-only">
            {children}
          </p>
          <div aria-hidden="true">{skeleton}</div>
        </>
      ) : (
        <Status>{children}</Status>
      )}
    </div>
  );
}

/** What a settings page says when a save fails because the settings changed since the page read them; the page reads them again. */
export const settingsChanged = 'Settings changed since you opened this page';

/**
 * A failed request with its message. `title` says what was not done ("The group was not created"). A change refused because the object
 * changed meanwhile says so instead, with `changed` or "Settings changed since you opened this page", and every read of the page is
 * reloaded (app/security.ts).
 */
export function Failure({
  error,
  retry,
  className,
  title,
  changed,
}: {
  error: unknown;
  retry?: () => void;
  className?: string;
  title?: string;
  changed?: string;
}) {
  if (error instanceof DOMException && error.name === 'AbortError') return null;
  const stale = revisionChanged(error);
  return (
    <div role="alert" className={cn('my-4 flex gap-3 rounded-lg bg-danger-container px-4 py-3 text-danger', className)}>
      <AlertTriangleIcon className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
      <div className="grid min-w-0 gap-1">
        <strong className="font-medium">
          {error instanceof NetworkError && error.unconfirmed
            ? 'We could not confirm this change'
            : stale
              ? (changed ?? settingsChanged)
              : (title ?? 'Unable to complete the request')}
        </strong>
        <p className="text-foreground">
          {stale && !changed ? 'The page now shows the current settings.' : error instanceof Error ? error.message : 'Please try again.'}
        </p>
        {error instanceof BrowserError && error.correlationId && (
          <p className="text-sm text-muted-foreground">
            Reference for support: <span className="select-all font-mono">{error.correlationId}</span>
          </p>
        )}
        {retry && (
          <Button type="button" variant="outline" size="sm" className="mt-2 w-fit border-current text-danger" onClick={retry}>
            <RotateCwIcon />
            Try again
          </Button>
        )}
      </div>
    </div>
  );
}

/** The Corfedo logo for the active theme, in one color or with the mark in the brand accent. */
export function Brand({ className, twoTone }: { className?: string; twoTone?: boolean }) {
  const variant = twoTone ? '-two-tone' : '';
  return (
    <>
      <img className={cn('dark:hidden', className)} src={`/branding/logo-light${variant}.svg`} alt="Corfedo" width="152" height="36" />
      <img className={cn('hidden dark:block', className)} src={`/branding/logo-dark${variant}.svg`} alt="Corfedo" width="152" height="36" />
    </>
  );
}

/** The 40 px `muted` tile that holds an object's 24 px icon, usually a brand mark, in object headers and link tiles. */
export function IconTile({ children }: PropsWithChildren) {
  return (
    <span aria-hidden="true" className="flex size-10 shrink-0 items-center justify-center rounded-md bg-muted [&_svg]:size-6">
      {children}
    </span>
  );
}

/** Sets the document title to `<page> · <tenant> · Corfedo`. */
export function useDocumentTitle(page: string) {
  const tenant = useContext(ScopeContext)?.tenant?.name;
  useEffect(() => {
    document.title = [page, tenant, 'Corfedo'].filter(Boolean).join(' · ');
  }, [page, tenant]);
}

/**
 * The page header: an optional breadcrumb link to the parent, the `h1`, at most one sentence of description and the
 * page actions aligned right. The document title is `<page> · <tenant> · Corfedo`, where `page` defaults to the heading.
 * `badges` follow the title. With `icon` it is an object header (a provider, a sign-in connection): the icon, usually a brand mark, sits
 * in a 40 px tile before the title and the description is the object's line of facts.
 */
export function PageTitle({
  title,
  page,
  trail,
  actions,
  icon,
  badges,
  children,
}: PropsWithChildren<{ title: string; page?: string; trail?: ReactNode; actions?: ReactNode; icon?: ReactNode; badges?: ReactNode }>) {
  useDocumentTitle(page ?? title);
  const heading = (
    <h1 tabIndex={-1} className="text-2xl font-semibold tracking-[-0.01em] text-balance">
      {title}
    </h1>
  );
  return (
    <header className={cn('mb-8 flex flex-wrap justify-between gap-x-4 gap-y-3', icon ? 'items-start' : 'items-end')}>
      <div className="grid min-w-0 gap-1">
        {trail && (
          <nav aria-label="Breadcrumb" className="text-sm text-muted-foreground">
            {trail}
          </nav>
        )}
        {icon ? (
          <div className="flex min-w-0 items-start gap-3">
            <IconTile>{icon}</IconTile>
            <div className="grid min-w-0 gap-0.5">
              <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
                {heading}
                {badges}
              </div>
              {children && <div className="min-w-0 max-w-[75ch] text-muted-foreground">{children}</div>}
            </div>
          </div>
        ) : (
          <>
            {badges ? (
              <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
                {heading}
                {badges}
              </div>
            ) : (
              heading
            )}
            {children && <p className="max-w-[75ch] text-muted-foreground">{children}</p>}
          </>
        )}
      </div>
      {actions && <div className={cn('flex flex-wrap items-center gap-2', icon && 'sm:mt-auto')}>{actions}</div>}
    </header>
  );
}

/**
 * A callout: one condition that must stay visible, with its status icon, a sentence that leads with its point in bold and at most one
 * action at the right. `alert` announces it at once (a failure or an outcome after an action); otherwise it is a polite status.
 */
export function Callout({
  tone,
  title,
  children,
  action,
  alert,
  className,
}: PropsWithChildren<{
  tone: 'info' | 'warning' | 'success' | 'danger';
  title?: ReactNode;
  action?: ReactNode;
  alert?: boolean;
  className?: string;
}>) {
  const Icon = { info: InfoIcon, warning: AlertTriangleIcon, success: CheckCircle2Icon, danger: AlertTriangleIcon }[tone];
  return (
    <div
      role={alert ? 'alert' : 'status'}
      className={cn(
        'flex flex-wrap items-center gap-x-4 gap-y-2 rounded-lg px-4 py-3',
        {
          info: 'bg-info-container',
          warning: 'bg-warning-container',
          success: 'bg-success-container',
          danger: 'bg-danger-container',
        }[tone],
        className,
      )}
    >
      <div className="flex min-w-0 flex-1 basis-80 items-start gap-3">
        <Icon
          className={cn(
            'mt-0.5 size-4 shrink-0',
            { info: 'text-info', warning: 'text-warning', success: 'text-success', danger: 'text-danger' }[tone],
          )}
          aria-hidden="true"
        />
        <p className="min-w-0 max-w-[75ch] text-foreground">
          {title && <strong className="font-semibold">{title} </strong>}
          {children}
        </p>
      </div>
      {action}
    </div>
  );
}

/** A titled section on a page: flat on the canvas, separated from the next section by spacing. */
export function Section({
  title,
  description,
  actions,
  children,
  className,
}: PropsWithChildren<{ title: string; description?: ReactNode; actions?: ReactNode; className?: string }>) {
  return (
    <section className={cn('mb-8', className)}>
      <div className="mb-3 flex flex-wrap items-end justify-between gap-3">
        <div className="grid gap-1">
          <h2 className="text-base font-semibold">{title}</h2>
          {description && <p className="max-w-[75ch] text-muted-foreground">{description}</p>}
        </div>
        {actions}
      </div>
      {children}
    </section>
  );
}

/** An underlined route tab: a router `Link` with this class marks the active view. */
export const routeTab =
  'relative inline-flex h-9 shrink-0 items-center px-1 text-muted-foreground transition-colors duration-150 ease-out hover:text-foreground ' +
  'data-[status=active]:font-medium data-[status=active]:text-foreground data-[status=active]:after:absolute ' +
  'data-[status=active]:after:inset-x-0 data-[status=active]:after:bottom-0 data-[status=active]:after:h-0.5 data-[status=active]:after:bg-primary-accent';

/**
 * The row of route tabs. On a narrow screen the tabs scroll on their own, so they do not widen the page. The divider is an inset shadow and
 * the active underline sits inside the row: the scroll box clips a border's edge, and anything below its edge would scroll vertically.
 */
export const routeTabs = 'flex gap-5 overflow-x-auto shadow-[inset_0_-1px_0_var(--border)] [scrollbar-width:none]';
