import { useQuery } from '@tanstack/react-query';
import { ArrowLeftIcon, DownloadIcon } from 'lucide-react';
import type { BrowserConversationFile } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Failure } from '../../../components/Primitives';
import { DataTable, type Column } from '../../../components/corfedo/DataTable';
import { FileTypeIcon } from '../../../lib/code-icons/CodeIcons';
import { ago, formatDateTime } from '../../../lib/time';
import { fileSize } from '../../repositories/model';
import { fileContentHref, filesQuery } from '../data/queries';
import { fileOf, fileToken } from '../url';
import { current, fileName, origin, typeName } from './model';
import { Button } from '@/components/ui/button';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';

/**
 * The thread's Files view: every file the agent wrote, by its current version, with type, size,
 * version, the message whose answer wrote it and when. Selecting a file opens it in the preview; each has Download. Files are read-only.
 */
export function FilesView({
  conversationId,
  preview,
  onOpen,
  onBack,
}: {
  conversationId: string;
  preview?: string;
  onOpen: (token: string) => void;
  onBack: () => void;
}) {
  const scope = useSecurityScope();
  const files = useQuery(filesQuery(scope, conversationId));
  const open = fileOf(preview);
  const columns: Column<BrowserConversationFile>[] = [
    {
      header: 'Name',
      primary: true,
      cell: (file) => (
        <span className="flex min-w-0 items-center gap-2" title={file.path}>
          <FileTypeIcon path={file.path} className="size-4 shrink-0" />
          <span className="min-w-0 truncate">{file.path}</span>
        </span>
      ),
    },
    { header: 'Type', cell: (file) => typeName(current(file).mediaType), narrow: 'hide' },
    { header: 'Size', type: 'number', cell: (file) => fileSize(Number(current(file).size)) },
    { header: 'Version', type: 'number', cell: (file) => `v${current(file).version}` },
    { header: 'Message', cell: (file) => origin(current(file)), narrow: 'hide' },
    {
      header: 'Written',
      type: 'date',
      cell: (file) => (
        <time dateTime={current(file).writtenAt} title={formatDateTime(current(file).writtenAt)}>
          {ago(current(file).writtenAt)}
        </time>
      ),
    },
    {
      header: 'Actions',
      type: 'actions',
      cell: (file) => (
        <Tooltip>
          <TooltipTrigger asChild>
            <Button asChild variant="ghost" size="icon-sm" className="text-muted-foreground">
              <a
                href={fileContentHref(conversationId, file.path, Number(current(file).version))}
                download={fileName(file.path)}
                aria-label={`Download ${file.path}`}
              >
                <DownloadIcon />
              </a>
            </Button>
          </TooltipTrigger>
          <TooltipContent>Download</TooltipContent>
        </Tooltip>
      ),
    },
  ];
  return (
    <section aria-labelledby="files-title" className="grid content-start gap-4">
      <header className="flex items-center gap-2">
        <Button variant="ghost" size="sm" className="-ml-2 text-muted-foreground" onClick={onBack}>
          <ArrowLeftIcon />
          Conversation
        </Button>
      </header>
      <h2 id="files-title" className="text-lg font-semibold">
        Files
      </h2>
      {files.isError ? (
        <Failure error={files.error} retry={() => void files.refetch()} />
      ) : (
        <DataTable
          caption="Files"
          columns={columns}
          rows={files.data?.files}
          rowKey={(file) => file.path}
          empty={<p className="text-sm text-muted-foreground">No files yet. Files the agent writes appear here.</p>}
          onSelect={(file) => onOpen(fileToken({ path: file.path, version: Number(current(file).version) }))}
          selected={(file) => open?.path === file.path}
        />
      )}
    </section>
  );
}
