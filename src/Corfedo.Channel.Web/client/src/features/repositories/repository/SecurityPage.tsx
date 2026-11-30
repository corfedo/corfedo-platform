import { useNavigate, useSearch } from '@tanstack/react-router';
import { usePreview } from '../../../components/corfedo/PreviewHost';
import { ReferencePreviewHost } from '../../references/ReferencePreview';
import { FindingsTable } from '../../security/findings/FindingsPage';
import type { FindingsSearch } from '../../security/search';
import { useRepository } from './context';
import { SecurityCoverage, SecurityCoverageGaps } from './SecurityCoverage';

/**
 * The repository's findings: the findings queue fixed to the
 * repository, with its coverage and what its latest check did not cover above the table, the queue's filters and the finding preview with
 * triage.
 */
export function SecurityPage() {
  const repository = useRepository();
  const search = useSearch({ from: '/workspace/repositories/$repository/security' }) as FindingsSearch;
  const navigate = useNavigate({ from: '/repositories/$repository/security' });
  const go = (next: Partial<FindingsSearch>, replace = false) => navigate({ search: (previous) => ({ ...previous, ...next }), replace });
  const preview = usePreview(search.preview);
  return (
    <>
      <FindingsTable
        search={search}
        go={go}
        preview={preview}
        repositoryId={repository.repositoryId}
        coverage={
          <div className="grid gap-2">
            <SecurityCoverage repository={repository} link={false}>
              {(content) => <p className="text-sm">{content}</p>}
            </SecurityCoverage>
            <SecurityCoverageGaps repository={repository} />
          </div>
        }
      />
      <ReferencePreviewHost preview={preview} overlay="page" />
    </>
  );
}
