import type { ReactNode } from 'react';
import { ChevronRightIcon } from 'lucide-react';
import type { BrowserAdvisory } from '../../../api/generated';
import { attributionName, cvssMetrics, displaySeverity, licenceNames, unscoredReason } from '../model';
import { CweAttribution } from '../parts';

function CvssMetrics({ vector }: { vector: string }) {
  const parsed = cvssMetrics(vector);
  if (!parsed) return null;
  return (
    <div className="rounded-lg border p-3">
      <h3 className="mb-2 font-medium">CVSS {parsed.version} base metrics</h3>
      <dl className="grid gap-1.5">
        {parsed.metrics.map((metric) => (
          <div key={metric.label} className="flex justify-between gap-3">
            <dt className="text-muted-foreground">{metric.label}</dt>
            <dd>{metric.value}</dd>
          </div>
        ))}
      </dl>
    </div>
  );
}

/**
 * Advisory classification facts for a page sidebar or the end of a preview: one section per fact, one value per line.
 * The severity badge and dates are left to the title line and timeline, so the score is the only severity shown here.
 * `children` adds sections about the finding after the advisory's own.
 */
export function AdvisoryFacts({ advisory, children }: { advisory: BrowserAdvisory; children?: ReactNode }) {
  const external = 'link';
  const heading = advisory.advisory;
  const reason = heading.severity === 'NotCalculated' ? unscoredReason(advisory) : undefined;
  return (
    <div className="grid content-start divide-y text-sm [&>section]:py-4 [&>section:first-child]:pt-0">
      <Facts title="CVSS score">
        {advisory.cvssV3Score != null ? (
          <p className="tabular">
            <span className="text-base font-medium">{Number(advisory.cvssV3Score).toFixed(1)}</span>{' '}
            <span className="text-muted-foreground">/ 10</span>
          </p>
        ) : (
          <p className="text-muted-foreground">{reason ?? 'Not scored'}</p>
        )}
        {advisory.publisherSeverity && (
          <p className="mt-1 text-muted-foreground">
            {heading.severitySource ? attributionName(heading.severitySource) : 'The publisher'} rates it{' '}
            {displaySeverity(advisory.publisherSeverity)}
          </p>
        )}
        {advisory.cvssV3Vector && (
          <div className="mt-3 grid gap-2">
            <CvssMetrics vector={advisory.cvssV3Vector} />
            <p className="font-mono text-xs break-all text-muted-foreground">{advisory.cvssV3Vector}</p>
          </div>
        )}
      </Facts>
      {advisory.weaknesses.length > 0 && (
        <Facts title="Weaknesses">
          <div className="grid gap-2">
            {advisory.weaknesses.map((weakness) => (
              <Weakness key={weakness.cweId} id={weakness.cweId} name={weakness.name} summary={weakness.summary} />
            ))}
          </div>
        </Facts>
      )}
      <Facts title="Identifiers">
        {[heading.advisoryId, ...advisory.aliases].map((id) => (
          <p key={id} className="font-mono text-code">
            {id}
          </p>
        ))}
      </Facts>
      <Facts title={advisory.members.length > 1 ? 'Sources' : 'Source'}>
        {advisory.members.map((member) => (
          <div key={member.source.osvId} className="grid gap-0.5">
            <a href={member.source.recordUrl} target="_blank" rel="noreferrer noopener" className={external}>
              {attributionName(member.source)}
            </a>
            <span className="text-muted-foreground">{licenceNames[member.source.licence]}</span>
            <span className="text-muted-foreground">via OSV</span>
          </div>
        ))}
      </Facts>
      {children}
      {advisory.weaknesses.some((weakness) => weakness.name) && (
        <footer className="pt-4">
          <CweAttribution catalogue={advisory.weaknessCatalogue} />
        </footer>
      )}
    </div>
  );
}

/** A CWE by ID and name, expanding to its summary and the MITRE entry. Without catalogue data it is the ID linking to MITRE. */
function Weakness({ id, name, summary }: { id: string; name?: string | null; summary?: string | null }) {
  const url = `https://cwe.mitre.org/data/definitions/${id.slice(4)}.html`;
  if (!name)
    return (
      <a href={url} target="_blank" rel="noreferrer noopener" className="font-mono text-code link">
        {id}
      </a>
    );
  return (
    <details className="group">
      <summary className="flex cursor-pointer list-none gap-1.5 rounded-sm [&::-webkit-details-marker]:hidden">
        <ChevronRightIcon
          className="mt-0.5 size-4 shrink-0 text-muted-foreground transition-transform group-open:rotate-90 motion-reduce:transition-none"
          aria-hidden="true"
        />
        <span>
          <span className="font-mono text-code">{id}</span> <span className="text-muted-foreground">{name}</span>
        </span>
      </summary>
      <p className="mt-1 ml-5.5">
        {summary}{' '}
        <a href={url} target="_blank" rel="noreferrer noopener" className="link">
          Learn more on MITRE
        </a>
      </p>
    </details>
  );
}

export function References({ urls }: { urls: string[] }) {
  return (
    <section>
      <h3 className="mb-1.5 text-sm font-medium">References</h3>
      <ul className="grid gap-1 text-sm">
        {urls.map((url) => (
          <li key={url} className="min-w-0 break-all">
            <a href={url} target="_blank" rel="noreferrer noopener" className="link">
              {url}
            </a>
          </li>
        ))}
      </ul>
    </section>
  );
}

export function Facts({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section>
      <h2 className="mb-1.5 text-xs font-medium text-muted-foreground">{title}</h2>
      {children}
    </section>
  );
}
