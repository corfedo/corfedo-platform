import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { DownloadIcon } from 'lucide-react';
import { useSecurityScope } from '../../../app/context';
import { Failure, Loading } from '../../../components/Primitives';
import { SyntaxBlock } from '../../../components/corfedo/CodeSnippet';
import { Markdown } from '../../../components/corfedo/Markdown';
import { PreviewAction, PreviewPanel } from '../../../components/corfedo/PreviewPanel';
import type { PanelControls } from '../../../components/corfedo/PreviewHost';
import { SegmentedControl } from '../../../components/corfedo/SegmentedControl';
import { FileTypeIcon } from '../../../lib/code-icons/CodeIcons';
import { formatDateTime } from '../../../lib/time';
import { fileSize } from '../../repositories/model';
import { fileContentHref, filesQuery, fileTextQuery } from '../data/queries';
import { useCitations } from '../thread/Citations';
import { fileToken, type FileVersion } from '../url';
import { fileName, origin, previewLimit, typeLanguage, typeName, versionOf } from './model';
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select';

/**
 * A version of a thread's file in the preview: Markdown rendered with its citations (Raw shows the source), other text as highlighted
 * code, and a version too large to show as its facts. The header names the version, the message that wrote it and when; earlier versions
 * are chosen from the version menu. Download saves the version shown.
 */
export function FilePreview({
  conversationId,
  file,
  onOpen,
  controls,
}: {
  conversationId: string;
  file: FileVersion;
  onOpen: (token: string) => void;
  controls: PanelControls;
}) {
  const scope = useSecurityScope();
  const files = useQuery(filesQuery(scope, conversationId));
  const found = versionOf(files.data?.files, file.path, file.version);
  const shown = !!found && Number(found.version.size) <= previewLimit;
  const text = useQuery({ ...fileTextQuery(scope, conversationId, file.path, file.version), enabled: shown });
  const [raw, setRaw] = useState(false);
  const resolve = useCitations();
  const markdown = found?.version.mediaType === 'text/markdown';
  const icon = <FileTypeIcon path={file.path} />;
  if (files.isPending)
    return (
      <PreviewPanel icon={icon} title={fileName(file.path)} {...controls}>
        <Loading className="p-4">Loading file…</Loading>
      </PreviewPanel>
    );
  if (!found)
    return (
      <PreviewPanel icon={icon} title={fileName(file.path)} {...controls}>
        {files.isError ? (
          <Failure className="m-4" error={files.error} retry={() => void files.refetch()} />
        ) : (
          <p className="p-4 text-sm text-muted-foreground">This file version does not exist.</p>
        )}
      </PreviewPanel>
    );
  const { version } = found;
  const facts = [
    file.path,
    typeName(version.mediaType),
    `${Number(version.lineCount).toLocaleString('en-US')} ${Number(version.lineCount) === 1 ? 'line' : 'lines'}`,
    fileSize(Number(version.size)),
    origin(version),
    formatDateTime(version.writtenAt),
  ]
    .filter(Boolean)
    .join(' · ');
  return (
    <PreviewPanel
      icon={icon}
      title={fileName(file.path)}
      provenance={<span title={facts}>{facts}</span>}
      {...controls}
      actions={
        <PreviewAction label="Download" asChild>
          <a href={fileContentHref(conversationId, file.path, file.version)} download={fileName(file.path)}>
            <DownloadIcon />
          </a>
        </PreviewAction>
      }
      toolbar={
        <>
          {found.file.versions.length > 1 && (
            <Select value={String(file.version)} onValueChange={(value) => onOpen(fileToken({ path: file.path, version: Number(value) }))}>
              <SelectTrigger size="sm" aria-label="Version">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                {found.file.versions.map((item, index) => (
                  <SelectItem key={String(item.version)} value={String(item.version)}>
                    {`v${item.version}${index === 0 ? ' (current)' : ''}`}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
          )}
          {markdown && shown && (
            <SegmentedControl
              label="View"
              value={raw ? 'raw' : 'rendered'}
              onValueChange={(value) => setRaw(value === 'raw')}
              options={[
                { value: 'rendered', label: 'Rendered' },
                { value: 'raw', label: 'Raw' },
              ]}
              className="ml-auto"
            />
          )}
        </>
      }
    >
      {!shown ? (
        <p className="p-4 text-sm text-muted-foreground">
          This {fileSize(Number(version.size))} file is too large to display. Download it to read it.
        </p>
      ) : text.isPending ? (
        <Loading className="p-4">Loading file…</Loading>
      ) : text.isError ? (
        <Failure className="m-4" error={text.error} retry={() => void text.refetch()} />
      ) : markdown && !raw ? (
        <div className="px-4 py-3">
          <Markdown text={text.data} size="sm" reference={resolve} />
        </div>
      ) : (
        <SyntaxBlock code={text.data} language={markdown ? 'markdown' : typeLanguage(version.mediaType)} />
      )}
    </PreviewPanel>
  );
}
