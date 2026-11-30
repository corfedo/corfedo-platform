import { useMutation } from '@tanstack/react-query';
import { browserDeleteDiscoveryRule, type BrowserDiscoveryRule } from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { refreshSources } from './queries';

/** Confirms and deletes a discovery rule with its runs and links; repositories stay. */
export function DeleteRule({ rule, onClose, onDeleted }: { rule: BrowserDiscoveryRule; onClose: () => void; onDeleted?: () => void }) {
  const write = useWriteAction('SourcesWrite');
  const scope = useSecurityScope();
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserDeleteDiscoveryRule({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { ruleId: rule.ruleId },
            body: { expectedRevision: rule.revision },
          }),
        ),
      ),
    onSuccess: () => {
      refreshSources(scope);
      onClose();
      onDeleted?.();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Delete ${rule.name}?`}
      description={
        <p>
          The rule, its runs and its repository links are removed. Repositories it added stay in the workspace and keep their other links.
        </p>
      }
      action="Delete rule"
      pendingAction="Deleting…"
      destructive
      pending={remove.isPending}
      error={remove.error ?? undefined}
      errorTitle="The rule was not deleted"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}
