import { Link } from '@tanstack/react-router';
import { ArrowRightIcon } from 'lucide-react';
import type { BrowserSecurityUpgradeCandidate } from '../../../api/generated';
import { cn } from '@/lib/utils';
import { packageFilter, packageToken } from '../model';
import { SeverityBadge, mono } from '../parts';

const count = (value: number | string) => Number(value).toLocaleString('en-US');
const link = 'font-medium link';

/**
 * Package versions with open findings and the lowest published fixed version that addresses the most of them, as the
 * backend chose them from advisory data. The package name opens the package page, the addressed count exactly the findings
 * the candidate addresses, and View all findings for this version every open finding of the package version. Package
 * versions still being evaluated have no row and are counted below.
 */
export function UpgradeCandidates({ candidates, pending }: { candidates: BrowserSecurityUpgradeCandidate[]; pending: number | string }) {
  return (
    <div className="grid gap-2">
      <p className="max-w-[75ch] text-xs text-muted-foreground">Versions with security fixes. Check compatibility before upgrading.</p>
      {candidates.length > 0 ? (
        <ul className="surface-group divide-y divide-hairline overflow-hidden">
          {candidates.map((item) => {
            const key = { ecosystem: item.ecosystem, name: item.canonicalName };
            const findings = { package: packageFilter(key), version: item.version };
            return (
              <li key={`${item.ecosystem}|${item.canonicalName}|${item.version}`} className="grid gap-1 px-3 py-2">
                <span className={cn(mono, 'flex min-w-0 flex-wrap items-center gap-x-1.5')}>
                  <Link
                    to="/security/packages/$packageId"
                    params={{ packageId: packageToken(key) }}
                    search={{ version: item.version }}
                    className="truncate font-medium hover:underline"
                  >
                    {item.packageName}
                  </Link>
                  <span className="text-muted-foreground">{item.version}</span>
                  {item.declared && <span className="font-sans text-xs text-muted-foreground">(declared)</span>}
                  <ArrowRightIcon className="size-3.5 text-muted-foreground" aria-label="upgrade to" />
                  <span>{item.candidate}</span>
                </span>
                <span className="flex flex-wrap items-center gap-x-2 gap-y-1 text-xs text-muted-foreground">
                  <SeverityBadge severity={item.severity} />
                  <Link to="/security/findings" search={{ ...findings, upgrade: item.candidate }} className={cn(link, 'tabular')}>
                    Addresses {count(item.addressedFindings)} of {count(item.openFindings)} open findings
                  </Link>
                  {Number(item.remainingAdvisories) > 0 && (
                    <span className="tabular">
                      · {item.candidate} still has{' '}
                      {Number(item.remainingAdvisories) === 1
                        ? '1 known vulnerability'
                        : `${count(item.remainingAdvisories)} known vulnerabilities`}
                    </span>
                  )}
                  <Link to="/security/findings" search={findings} className={link}>
                    View all findings for this version
                  </Link>
                </span>
              </li>
            );
          })}
        </ul>
      ) : (
        <p className="text-muted-foreground">
          No published fixed version addresses an open finding of an installed or exactly declared version.
        </p>
      )}
      {Number(pending) > 0 && (
        <p className="text-xs text-muted-foreground tabular">
          {Number(pending) === 1 ? '1 package version is' : `${count(pending)} package versions are`} still being evaluated.
        </p>
      )}
    </div>
  );
}
