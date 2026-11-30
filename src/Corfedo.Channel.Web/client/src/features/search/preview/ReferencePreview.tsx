import { useNavigate } from '@tanstack/react-router';
import { usePreviewOpener, type PanelControls } from '../../../components/corfedo/PreviewHost';
import { narrow } from '../query/edit';
import { previewToken, type PreviewTarget } from '../url';
import { SearchPreview } from './SearchPreview';

/**
 * A file or directory in the preview of a page other than search: the whole file or the directory's listing, its links followed in the
 * same panel, scope actions opening the search page.
 */
export function SourceReferencePreview({ target, onBack, onClose }: { target: PreviewTarget } & PanelControls) {
  const navigate = useNavigate();
  const opener = usePreviewOpener();
  return (
    <SearchPreview
      target={target}
      whole
      onBack={onBack}
      onClose={onClose}
      onNavigate={(next) => opener?.open(previewToken(next))}
      onScope={(narrowing) => void navigate({ to: '/search', search: { q: narrow('', narrowing) } })}
    />
  );
}
