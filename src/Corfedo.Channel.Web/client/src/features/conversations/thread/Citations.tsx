import { createContext, useCallback, useContext, useRef } from 'react';
import { useNavigate } from '@tanstack/react-router';
import { EvidenceChip } from '../../../components/corfedo/Evidence';
import { repositoryParam } from '../../repositories/address';
import { previewToken } from '../../search/url';
import { advisoryToken, findingToken } from '../../security/model';
import { evidenceTarget, parseCitation, type CitedEvidence, type EvidenceLookup } from '../model';

/*
 * Citations of a thread: the conversation's evidence by key and the chips that `cite:` links render as, in answers and in files.
 */

/** The open preview, the run whose sources the panel lists, and the actions that open them. */
export const PreviewState = createContext<{
  preview?: string;
  sources?: string;
  open: (token: string) => void;
  showSources: (runId: string) => void;
}>({
  open: () => {},
  showSources: () => {},
});

/**
 * The evidence of the conversation's loaded runs and of the live run's completed tool calls by citation key. Keys are conversation-wide,
 * so an answer resolves keys its run did not return, also while it streams.
 */
export const ConversationEvidence = createContext<EvidenceLookup>(new Map());

/**
 * A citation chip. A file's chip carries the lines of the citations merged into it and opens the whole file at the first of them; a
 * directory's, a finding's and an advisory's open their previews; a repository's, or its root directory's, opens the repository's page
 * when the reader can see it.
 */
function EvidenceButton({ evidence, lines }: { evidence: CitedEvidence; lines: [number, number][] }) {
  const { preview, open } = useContext(PreviewState);
  const navigate = useNavigate();
  const repository = evidence.repositoryName ?? 'Repository without access';
  if (evidence.kind === 'advisory' && evidence.advisoryId) {
    const token = advisoryToken(evidence.advisoryId);
    return <EvidenceChip kind="advisory" repository="" path={evidence.advisoryId} active={preview === token} onClick={() => open(token)} />;
  }
  if (evidence.kind === 'finding' && evidence.findingId && evidence.repositoryId) {
    const token = findingToken({ repositoryId: evidence.repositoryId, findingId: evidence.findingId });
    return (
      <EvidenceChip
        kind="finding"
        repository={repository}
        path={`Finding ${evidence.findingId}`}
        active={preview === token}
        onClick={() => open(token)}
      />
    );
  }
  const target = evidenceTarget(evidence, lines[0]);
  if (!target)
    return (
      <EvidenceChip
        kind="repository"
        repository={repository}
        path=""
        disabled={!evidence.repositoryName}
        onClick={() =>
          evidence.repositoryId &&
          void navigate({
            to: '/repositories/$repository',
            params: {
              repository: repositoryParam({ repositoryId: evidence.repositoryId, name: evidence.repositoryName ?? evidence.repositoryId }),
            },
          })
        }
      />
    );
  const token = previewToken(target);
  return target.kind === 'source' ? (
    <EvidenceChip repository={repository} path={target.path} lines={lines} active={preview === token} onClick={() => open(token)} />
  ) : (
    <EvidenceChip
      kind="directory"
      repository={repository}
      path={target.path || '.'}
      active={preview === token}
      onClick={() => open(token)}
    />
  );
}

/**
 * The evidence chip of a `cite:` link, by the conversation's evidence. Citations resolve against the latest evidence when they render. A
 * run's evidence holds every key its answer cites, so evidence added later (an earlier page, a streamed tool result) changes nothing in a
 * rendered answer, and its Markdown does not render again. A key the loaded evidence does not hold renders as its label.
 */
export function useCitations() {
  const conversationEvidence = useContext(ConversationEvidence);
  const evidenceNow = useRef(conversationEvidence);
  evidenceNow.current = conversationEvidence;
  return useCallback((href: string, also: string[]) => {
    const citation = parseCitation(href);
    const item = citation && evidenceNow.current.get(citation.key);
    const lines = [citation, ...also.map(parseCitation)].flatMap((x) => (x?.lines ? [x.lines] : []));
    return (
      item && (
        <EvidenceButton
          evidence={item}
          lines={lines.filter((x, index) => lines.findIndex((y) => y[0] === x[0] && y[1] === x[1]) === index)}
        />
      )
    );
  }, []);
}
