import { Link } from '@tanstack/react-router';
import type { BrowserMemberDirectory, BrowserMemberStatus } from '../../api/generated';
import { cellLink } from '../../components/corfedo/DataTable';
import { templates } from '../setup/templates';
import { Badge } from '@/components/ui/badge';

/** The identity provider a directory's preset names, as a place to make a change; a generic preset has no product name. */
export const providerOf = (directory: Pick<BrowserMemberDirectory, 'preset'>) =>
  directory.preset === 'Generic' ? 'the identity provider' : templates[directory.preset].label;

/**
 * The directory's label in running text: its sign-in connection, and the provider when the preset names one that the connection's name does
 * not already carry ("Okta", "Entra ID" for Microsoft Entra ID, "Acme SSO (Okta)").
 */
export function directoryLabel(directory: BrowserMemberDirectory) {
  if (directory.preset === 'Generic') return directory.connectionName;
  const [name, provider] = [directory.connectionName, templates[directory.preset].label];
  const [a, b] = [name.toLocaleLowerCase(), provider.toLocaleLowerCase()];
  return a.includes(b) || b.includes(a) ? name : `${name} (${provider})`;
}

/** A link to the Provisioning tab of the directory's connection. */
export function DirectoryLink({ directory }: { directory: BrowserMemberDirectory }) {
  return (
    <Link to="/settings/sign-in/$connectionId/provisioning" params={{ connectionId: directory.connectionId }} className={cellLink}>
      {directoryLabel(directory)}
    </Link>
  );
}

/** Whether the member has access to the workspace. */
export const hasAccess = (status: BrowserMemberStatus[]) => status.includes('Active');
/** Whether the member is suspended in Corfedo, which Suspend and Restore change. */
export const suspendedHere = (status: BrowserMemberStatus[]) => status.includes('Suspended');

/**
 * The member's status from the server: Active, or each thing that keeps them out (suspended in Corfedo, deactivated in the managing
 * directory, not provisioned by a directory that requires it, the disabled account). `restrictionsOnly` leaves out the Active badge.
 */
export function MemberStatus({
  status,
  managing,
  restrictionsOnly = false,
}: {
  status: BrowserMemberStatus[];
  managing?: BrowserMemberDirectory | null;
  restrictionsOnly?: boolean;
}) {
  return (
    <span className="inline-flex flex-wrap gap-1.5">
      {status.map((item) =>
        item === 'Active' ? (
          !restrictionsOnly && (
            <Badge key={item} variant="success">
              Active
            </Badge>
          )
        ) : item === 'Suspended' ? (
          <Badge key={item} variant="warning">
            {managing ? 'Suspended in Corfedo' : 'Suspended'}
          </Badge>
        ) : item === 'DirectoryDeactivated' ? (
          <Badge key={item} variant="danger">
            Deactivated in {managing ? providerOf(managing) : 'the identity provider'}
          </Badge>
        ) : item === 'NotProvisioned' ? (
          <Badge key={item} variant="warning">
            Not provisioned
          </Badge>
        ) : (
          <Badge key={item} variant="danger">
            Account disabled
          </Badge>
        ),
      )}
    </span>
  );
}
