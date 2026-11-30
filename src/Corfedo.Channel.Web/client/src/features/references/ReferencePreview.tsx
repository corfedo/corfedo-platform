import { PreviewHost, type PanelControls, type Preview } from '../../components/corfedo/PreviewHost';
import { SourceReferencePreview } from '../search/preview/ReferencePreview';
import { decodePreview } from '../search/url';
import { DependencyPreview } from '../repositories/dependencies/DependencyPreview';
import { parseDependencyToken, parseFindingToken } from '../security/model';
import { AdvisoryPreview } from '../security/advisories/AdvisoryPage';
import { FindingPreview } from '../security/findings/FindingPage';
import { securityPreview } from '../security/search';

/**
 * A `preview` value that names a reference the preview shows: a file, directory or
 * repository, a finding, an advisory or a use of a package. Anything else is undefined.
 */
export const referencePreview = (value: unknown) =>
  securityPreview(value) ?? (typeof value === 'string' && decodePreview(value) ? value : undefined);

/** The preview of a reference token, by its kind; every page's preview shows references through it. */
export function ReferencePreview({ token, controls }: { token: string; controls: PanelControls }) {
  const finding = parseFindingToken(token);
  if (finding) return <FindingPreview finding={finding} {...controls} />;
  if (token.startsWith('advisory.')) return <AdvisoryPreview id={token.slice(9)} {...controls} />;
  const use = parseDependencyToken(token);
  if (use) return <DependencyPreview use={use} {...controls} />;
  const target = decodePreview(token);
  return target ? <SourceReferencePreview target={target} {...controls} /> : null;
}

/** The preview of a page whose items are all references. */
export function ReferencePreviewHost({ preview, overlay = true }: { preview: Preview; overlay?: boolean | 'page' }) {
  return (
    <PreviewHost preview={preview} overlay={overlay} render={(token, controls) => <ReferencePreview token={token} controls={controls} />} />
  );
}
