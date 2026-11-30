import { useContext, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link, useParams } from '@tanstack/react-router';
import { ExternalLinkIcon, ImageIcon } from 'lucide-react';
import { useSecurityScope } from '../../../app/context';
import { MarkdownLinked, type ImageSize } from '../../../components/corfedo/Markdown';
import { fileQuery } from '../data/queries';
import { rasterType, resolveRepositoryPath } from '../model';
import type { CodeSearch } from './url';

/**
 * A link to a path in the code browser; `commit` pins the revision (absent: the published build). Only a link to the open path is
 * active, so ancestor directories never carry `aria-current`.
 */
export function CodeLink({
  repository,
  path,
  commit,
  search,
  className,
  children,
  ...rest
}: {
  /** The repository's address param (`repositoryParam`). */
  repository: string;
  path: string;
  commit?: string;
  search?: Omit<CodeSearch, 'commit'>;
  className?: string;
  children: ReactNode;
  'aria-current'?: 'page';
  title?: string;
  onClick?: () => void;
  resetScroll?: boolean;
  tabIndex?: number;
  onFocus?: () => void;
}) {
  return (
    <Link
      to="/repositories/$repository/code/$"
      params={{ repository, _splat: path }}
      search={{ commit, ...search }}
      activeOptions={{ exact: true, includeSearch: false }}
      className={className}
      {...rest}
    >
      {children}
    </Link>
  );
}

/**
 * An image in a repository document: relative raster images are read from the repository at `revision` and shown as `data:` URLs;
 * other formats show a placeholder. External images are never fetched (the content security policy allows only application images);
 * they link to their source, except inside a link (a badge), where a compact chip with the alt text is the link's label.
 */
export function RepositoryImage({
  repositoryId,
  revision,
  documentPath,
  src,
  alt,
  size,
}: {
  repositoryId: string;
  revision: string;
  documentPath: string;
  src: string;
  alt: string;
  size?: ImageSize;
}) {
  const scope = useSecurityScope();
  const linked = useContext(MarkdownLinked);
  const external = /^https?:/i.test(src);
  const path = external ? undefined : resolveRepositoryPath(documentPath, src);
  const type = path && rasterType(path);
  const file = useQuery({ ...fileQuery(scope, repositoryId, revision, path ?? ''), enabled: !!type });
  if (type && file.data?.status === 'Found' && !file.data.truncated)
    return (
      <img
        src={`data:${type};base64,${file.data.content}`}
        alt={alt}
        width={size?.width}
        height={size?.height}
        className="inline max-w-full"
      />
    );
  if (external && linked)
    return (
      <span className="inline-flex w-fit items-center gap-1 rounded-sm border px-1.5 align-middle text-xs">
        <ImageIcon className="size-3 shrink-0 text-muted-foreground" aria-hidden="true" />
        {alt || 'Image'}
      </span>
    );
  return (
    <span className="inline-flex w-fit items-center gap-1.5 rounded-sm border border-dashed px-2 py-0.5 align-middle text-xs text-muted-foreground">
      <ImageIcon className="size-3.5 shrink-0" aria-hidden="true" />
      {alt || 'Image'}
      {external && (
        <a href={src} target="_blank" rel="noopener noreferrer nofollow" className="inline-flex items-center gap-0.5 link">
          Open image
          <ExternalLinkIcon className="size-3" aria-hidden="true" />
        </a>
      )}
      {type && file.isPending && <span className="sr-only">Loading</span>}
    </span>
  );
}
