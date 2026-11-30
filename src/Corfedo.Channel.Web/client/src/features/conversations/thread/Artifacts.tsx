import { useContext } from 'react';
import type { BrowserRunArtifact } from '../../../api/generated';
import { ArtifactCard } from '../../../components/corfedo/ArtifactCard';
import { fileSize } from '../../repositories/model';
import { fileContentHref } from '../data/queries';
import { fileName, typeName } from '../files/model';
import { fileToken } from '../url';
import { PreviewState } from './Citations';

/**
 * The artifacts a run returned, as cards below its answer. Each opens the file version it
 * shows in the preview, and Download saves that version.
 */
export function Artifacts({ conversationId, artifacts }: { conversationId: string; artifacts: BrowserRunArtifact[] }) {
  const { preview, open } = useContext(PreviewState);
  if (artifacts.length === 0) return null;
  return (
    <ul aria-label="Artifacts" className="grid gap-2">
      {artifacts.map((artifact) => {
        const version = Number(artifact.version);
        const token = fileToken({ path: artifact.path, version });
        return (
          <li key={artifact.artifactId}>
            <ArtifactCard
              active={preview === token}
              onOpen={() => open(token)}
              artifact={{
                id: artifact.artifactId,
                name: artifact.name,
                type: typeName(artifact.mediaType),
                size: fileSize(Number(artifact.size)),
                href: fileContentHref(conversationId, artifact.path, version),
                download: fileName(artifact.path),
              }}
            />
          </li>
        );
      })}
    </ul>
  );
}
