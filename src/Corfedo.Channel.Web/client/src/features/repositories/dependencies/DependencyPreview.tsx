import { useContext, type ReactNode } from 'react';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { ArrowRightIcon, ArrowUpRightIcon, ListTreeIcon, PackageIcon, ShieldAlertIcon } from 'lucide-react';
import type { BrowserDependencyTreeRow, BrowserDependencyUse } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { ShortPath } from '../../../components/corfedo/Evidence';
import { PreviewLink, type PanelControls } from '../../../components/corfedo/PreviewHost';
import { PreviewAction, PreviewPanel } from '../../../components/corfedo/PreviewPanel';
import { AskCorfedoAction } from '../../../components/corfedo/AskCorfedo';
import { cn } from '@/lib/utils';
import { findingsQuery } from '../../security/data/queries';
import {
  dependencyToken,
  ecosystemNames,
  findingToken,
  fixAdvice,
  packageFilter,
  packageReference,
  packageToken,
  type UseKey,
} from '../../security/model';
import { DeclarationSpecification, Field, QueryState, RepositoryFile, SeverityBadge, StateBadge, mono } from '../../security/parts';
import { dependenciesQuery, dependencyUseQuery, projectsQuery } from '../data/queries';
import { repositoryParamOf } from '../address';
import { RepositoryContext } from '../repository/context';
import { Tag } from './DependencyTree';
import {
  analysisNote,
  contextText,
  findingsStatus,
  plural,
  projectName,
  projectPlace,
  rowTags,
  rowUses,
  useKind,
  versionText,
} from './model';

const rowList = 'surface-group divide-y divide-hairline overflow-hidden';
const rowLink =
  'flex min-h-9 items-center gap-3 px-3 py-1.5 transition-colors duration-150 ease-out hover:bg-accent focus-visible:-outline-offset-2';

/**
 * One use of a package in a repository: its version, how it is used, its project
 * and files, its findings, the chains that bring it in, the packages it requires and that require it, and its other uses in the
 * repository. Every package listed selects that package; its files open in the panel at the indexed commit. Outside the repository's
 * pages, Show in dependencies opens the use on its Dependencies tab, with its path expanded.
 */
export function DependencyPreview({ use, onBack, onClose }: { use: UseKey } & PanelControls) {
  const scope = useSecurityScope();
  const pkg = { ecosystem: use.ecosystem, name: use.name };
  const query = useQuery(
    dependencyUseQuery(scope, use.repositoryId, {
      path: use.path,
      ecosystem: use.ecosystem,
      name: use.name,
      origin: use.origin,
      text: use.text,
      location: use.location,
      ordinal: use.ordinal,
      revision: use.revision,
    }),
  );
  const data = query.data,
    row = data?.row ?? undefined;
  const security = row?.security != null;
  const subject = row?.security?.subject ?? undefined;
  const findings = useQuery({
    ...findingsQuery(scope, {
      repositoryId: use.repositoryId,
      ecosystem: use.ecosystem,
      package: use.name,
      version: subject,
      state: ['Open', 'Uncertain'],
      limit: 20,
    }),
    enabled: security && !!subject,
  });
  // The repository's analysis state, from the tab's projects read: a clean statement needs a current analysis.
  const analysis = useInfiniteQuery({ ...projectsQuery(scope, use.repositoryId), enabled: security }).data?.pages[0]?.securityState;
  const others = useQuery({
    ...dependenciesQuery(scope, use.repositoryId, { ecosystem: use.ecosystem, package: use.name, limit: 100 }),
    enabled: !!data,
  });
  // The preview opens on the repository's own pages, whose repository gives the readable address; elsewhere the ID permalink.
  const current = useContext(RepositoryContext)?.repository;
  const address = current?.repositoryId === use.repositoryId ? repositoryParamOf(current) : use.repositoryId;
  const version = row ? versionText(row) : use.text;
  const status = row ? findingsStatus(row, analysis) : { kind: 'none' as const };
  const select = (target: BrowserDependencyTreeRow) =>
    dependencyToken({
      repositoryId: use.repositoryId,
      path: target.path,
      ecosystem: target.ecosystem,
      name: target.canonicalName,
      origin: target.kind === 'Package' ? 'Installed' : target.ecosystem === 'GithubActions' ? 'Action' : 'Declared',
      text: target.text,
      location: target.location ?? undefined,
      ordinal: target.ordinal == null ? undefined : Number(target.ordinal),
      revision: data?.revision,
    });
  const file = (path: string) => (
    <RepositoryFile repositoryId={use.repositoryId} path={path} commit={data?.commit ?? undefined} readable={!!data?.codeReadable} />
  );
  return (
    <PreviewPanel
      icon={<PackageIcon />}
      title={row?.name ?? use.name}
      provenance={ecosystemNames[use.ecosystem]}
      onBack={onBack}
      onClose={onClose}
      actions={
        <>
          <AskCorfedoAction
            reference={packageReference(pkg, version || undefined)}
            description={version ? 'Ask about this version' : 'Ask about this package'}
          />
          {current?.repositoryId !== use.repositoryId && (
            <PreviewAction label="Show in dependencies" asChild>
              <Link to="/repositories/$repository/dependencies" params={{ repository: address }} search={{ preview: dependencyToken(use) }}>
                <ListTreeIcon />
              </Link>
            </PreviewAction>
          )}
          {security && (
            <PreviewAction label="View findings" asChild>
              <Link
                to="/repositories/$repository/security"
                params={{ repository: address }}
                search={{ package: packageFilter(pkg), version: subject, state: 'open,uncertain' }}
              >
                <ShieldAlertIcon />
              </Link>
            </PreviewAction>
          )}
          <PreviewAction label="Open package page" asChild>
            <Link to="/security/packages/$packageId" params={{ packageId: packageToken(pkg) }}>
              <ArrowUpRightIcon />
            </Link>
          </PreviewAction>
        </>
      }
    >
      {!data ? (
        <QueryState query={query} loading="Loading dependency…" className="p-4" />
      ) : !row ? (
        <p className="p-4 text-muted-foreground">This dependency is no longer in the indexed commit.</p>
      ) : (
        <div className="grid grid-cols-1 gap-6 p-4">
          <dl className="divide-y">
            <Field label="Version">
              <span className={mono} title={row.text}>
                {version || '—'}
              </span>
              {row.kind === 'Requirement' && row.ecosystem !== 'GithubActions' && row.ecosystem !== 'Docker' && (
                <span className="ml-2 text-xs text-muted-foreground">declared</span>
              )}
            </Field>
            <Field label="How it’s used">
              <span className="inline-flex flex-wrap items-center gap-x-2 gap-y-1">
                {useKind(data)}
                {rowTags(row).map((tag) => (
                  <Tag key={tag}>{tag}</Tag>
                ))}
              </span>
              {contextText(row, row.kind === 'Requirement') && (
                <span className="mt-1 block font-mono text-xs text-muted-foreground">
                  {contextText(row, row.kind === 'Requirement', true)}
                </span>
              )}
            </Field>
            {data.project && (
              <Field label="Project">
                <span className="grid gap-1">
                  <span>
                    {projectName(data.project, current?.name.split('/').at(-1) ?? 'Repository root')}
                    {projectPlace(data.project) && <span className="text-muted-foreground"> · {projectPlace(data.project)}</span>}
                  </span>
                  {data.project.files.length > 0 && (
                    <span className="grid gap-0.5">
                      {data.project.files.map((item) => (
                        <span key={item.path} className="flex min-w-0 items-center gap-2">
                          {file(item.path)}
                        </span>
                      ))}
                    </span>
                  )}
                </span>
              </Field>
            )}
            {!data.project && <Field label="File">{file(row.path)}</Field>}
          </dl>

          {security && (
            <Section title="Findings">
              {status.kind === 'reason' || status.kind === 'partial' ? (
                <p className="text-muted-foreground">
                  {status.label}. {status.reason}
                </p>
              ) : status.kind === 'state' ? (
                <p className="text-muted-foreground">{status.text}</p>
              ) : status.kind === 'clean' ? (
                <p className="text-muted-foreground">No known vulnerabilities</p>
              ) : status.kind === 'none' || !findings.data ? (
                <QueryState query={findings} loading="Loading findings…" />
              ) : (
                <>
                  {analysis === 'Pending' && <p className="mb-2 text-xs text-muted-foreground">{analysisNote(analysis)}</p>}
                  <ul className={rowList}>
                    {findings.data.findings.map((item) => {
                      const advice = fixAdvice(item.fixedVersions, item.advisory.classification);
                      return (
                        <li key={item.findingId}>
                          <PreviewLink token={findingToken(item)} className={cn(rowLink, 'flex-wrap')}>
                            <SeverityBadge severity={item.severity} />
                            <StateBadge state={item.state} />
                            <span className="grid min-w-0 flex-1 gap-0.5">
                              <span className="truncate">{item.advisory.title ?? item.advisory.advisoryId}</span>
                              <span className="text-xs text-muted-foreground">
                                <span className="font-mono">{item.advisory.advisoryId}</span>
                                {advice.kind === 'upgrade' && (
                                  <>
                                    {' '}
                                    · Upgrade to <span className="font-mono">{advice.version}</span>
                                  </>
                                )}
                              </span>
                            </span>
                          </PreviewLink>
                        </li>
                      );
                    })}
                  </ul>
                </>
              )}
              {data.chains.some((chain) => chain.steps.length > 1) &&
                Number(row.security?.openFindings ?? 0) + Number(row.security?.uncertainFindings ?? 0) > 0 && (
                  <p className="mt-2 text-xs text-muted-foreground">
                    A path shows how the lockfile pulls the package in. It doesn’t mean the vulnerable code is called.
                  </p>
                )}
            </Section>
          )}

          {row.kind === 'Package' && (
            <Section title="Brought in by">
              {data.chains.length === 0 ? (
                <p className="text-muted-foreground">
                  {data.directness === 'Transitive'
                    ? 'Transitive. The lockfile does not record what requires it.'
                    : 'Not known to be direct or transitive.'}
                </p>
              ) : data.chains.every((chain) => chain.steps.length === 1) ? (
                <Declarations use={data} file={file} />
              ) : (
                <>
                  <ul className="grid gap-2">
                    {data.chains.map((chain, index) => (
                      <li key={index} className="flex flex-wrap items-center gap-x-1 gap-y-1">
                        {chain.steps.map((step, position) => (
                          <span key={position} className="inline-flex items-center gap-1">
                            {position > 0 && <ArrowRightIcon className="size-3 text-muted-foreground" aria-hidden="true" />}
                            {position === chain.steps.length - 1 ? (
                              <span className={cn(mono, 'font-medium')}>
                                {step.name} {versionText(step)}
                              </span>
                            ) : step.sourceKind === 'Local' ? (
                              <span className={mono}>
                                {step.name} {versionText(step)}
                              </span>
                            ) : (
                              <PreviewLink token={select(step)} className={cn(mono, 'hover:underline')}>
                                {step.name} {versionText(step)}
                              </PreviewLink>
                            )}
                          </span>
                        ))}
                        {chain.contexts.length > 0 && (
                          <span className="font-mono text-xs text-muted-foreground">{chain.contexts.join(', ')}</span>
                        )}
                      </li>
                    ))}
                  </ul>
                  {Number(data.otherChains) > 0 && (
                    <p className="mt-1 text-xs text-muted-foreground">and {plural(data.otherChains, 'other path', 'other paths')}</p>
                  )}
                </>
              )}
            </Section>
          )}
          {row.kind === 'Requirement' && data.declarations.length > 0 && (
            <Section title="Declared in">
              <Declarations use={data} file={file} />
            </Section>
          )}

          {row.kind === 'Package' && (
            <Section title="Depends on">
              <Packages rows={data.dependsOn} select={select} empty="No dependencies" />
            </Section>
          )}
          {row.kind === 'Package' && (
            <Section title="Required by">
              <Packages rows={data.requiredBy} select={select} empty="Nothing in the lockfile requires it" />
            </Section>
          )}

          <Section title="Other uses in this repository">
            {!others.data ? (
              <QueryState query={others} loading="Loading uses…" />
            ) : (
              (() => {
                const uses = others.data.rows
                  .flatMap((other) => rowUses(other).map((x) => ({ row: other, ...x })))
                  .filter(
                    (other) =>
                      !(
                        other.file.path === row.path &&
                        other.row.origin === use.origin &&
                        other.row.text === row.text &&
                        (other.use.location ?? undefined) === (row.location ?? undefined)
                      ),
                  );
                return uses.length === 0 ? (
                  <p className="text-muted-foreground">None</p>
                ) : (
                  <ul className={rowList}>
                    {uses.map((other) => (
                      <li key={`${other.row.origin}:${other.use.ordinal}:${other.file.path}`}>
                        <PreviewLink
                          token={dependencyToken({
                            repositoryId: use.repositoryId,
                            path: other.file.path,
                            ecosystem: other.row.ecosystem,
                            name: other.row.canonicalName,
                            origin: other.row.origin,
                            text: other.row.text,
                            location: other.use.location ?? undefined,
                            ordinal: Number(other.use.ordinal),
                            revision: data.revision,
                          })}
                          className={rowLink}
                        >
                          <span className={cn(mono, 'shrink-0')}>{versionText(other.row) || '—'}</span>
                          <span className="min-w-0 flex-1 truncate text-muted-foreground">
                            <ShortPath path={other.file.path} />
                          </span>
                          <span className="text-xs text-muted-foreground">
                            {other.row.origin === 'Installed'
                              ? other.row.directness
                              : other.row.origin === 'Action'
                                ? 'Workflow'
                                : 'Declared'}
                          </span>
                        </PreviewLink>
                      </li>
                    ))}
                  </ul>
                );
              })()
            )}
          </Section>
        </div>
      )}
    </PreviewPanel>
  );
}

/** The manifests declaring a direct dependency with their constraints and what the declarations state beyond them, and the lockfile resolving it. */
function Declarations({ use, file }: { use: BrowserDependencyUse; file: (path: string) => ReactNode }) {
  const row = use.row!;
  return (
    <ul className="grid gap-1">
      {use.declarations.map((declaration) => (
        <li key={`${declaration.path}|${declaration.constraint}`} className="flex min-w-0 flex-wrap items-center gap-x-2">
          {file(declaration.path)}
          <span className={mono}>{declaration.constraint || '—'}</span>
          <DeclarationSpecification specification={declaration.specification} file={file} />
          {rowTags({ scope: declaration.scope, ecosystem: row.ecosystem }).map((tag) => (
            <Tag key={tag}>{tag}</Tag>
          ))}
        </li>
      ))}
      {row.kind === 'Package' && (
        <li className="flex min-w-0 flex-wrap items-center gap-x-2 text-muted-foreground">Resolved in {file(row.path)}</li>
      )}
      {use.declarations.length === 0 && row.kind === 'Package' && (
        <li className="text-muted-foreground">Direct dependency of the lockfile</li>
      )}
    </ul>
  );
}

function Packages({
  rows,
  select,
  empty,
}: {
  rows: BrowserDependencyTreeRow[];
  select: (row: BrowserDependencyTreeRow) => string;
  empty: string;
}) {
  if (rows.length === 0) return <p className="text-muted-foreground">{empty}</p>;
  const content = (item: BrowserDependencyTreeRow) => (
    <>
      <span className={cn(mono, 'min-w-0 flex-1 truncate')}>{item.name}</span>
      {rowTags(item).map((tag) => (
        <Tag key={tag}>{tag}</Tag>
      ))}
      <span className={cn(mono, 'shrink-0 text-muted-foreground')}>{versionText(item)}</span>
      {item.security && Number(item.security.openFindings) + Number(item.security.uncertainFindings) > 0 && item.security.severity && (
        <SeverityBadge severity={item.security.severity} />
      )}
    </>
  );
  // A local package is the repository's own structure and has no use preview, so it is listed without a link.
  return (
    <ul className={rowList}>
      {rows.map((item) => (
        <li key={`${item.ordinal}`}>
          {item.sourceKind === 'Local' ? (
            <span className="flex min-h-9 items-center gap-3 px-3 py-1.5">{content(item)}</span>
          ) : (
            <PreviewLink token={select(item)} className={rowLink}>
              {content(item)}
            </PreviewLink>
          )}
        </li>
      ))}
    </ul>
  );
}

function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section>
      <h3 className="mb-2 font-medium">{title}</h3>
      {children}
    </section>
  );
}
