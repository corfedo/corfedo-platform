import { useEffect, useId, useRef, useState } from 'react';
import { CheckCircle2Icon, DownloadIcon } from 'lucide-react';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { Button } from '@/components/ui/button';
import type { KeyFile } from './keyFile';
import { saveFile } from '../../lib/download';

/**
 * Hands over a newly created key file once. The private key lives only in this component's props; `onDone` lets the
 * parent drop it. Focus moves to the heading on mount. Leaving before the first download asks for confirmation, and
 * closing the tab warns.
 */
export function KeyFileDownload({ file, fileName, onDone }: { file: KeyFile; fileName: string; onDone: () => void }) {
  const [downloaded, setDownloaded] = useState(false);
  const [confirming, setConfirming] = useState(false);
  const id = useId();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => heading.current?.focus(), []);
  useEffect(() => {
    if (downloaded) return;
    const warn = (event: BeforeUnloadEvent) => event.preventDefault();
    window.addEventListener('beforeunload', warn);
    return () => window.removeEventListener('beforeunload', warn);
  }, [downloaded]);
  const download = () => {
    saveFile(new Blob([JSON.stringify(file, null, 2) + '\n'], { type: 'application/json' }), fileName);
    setDownloaded(true);
  };
  return (
    <section aria-labelledby={`${id}-title`} className="grid gap-3">
      <div className="grid gap-1">
        <h3 id={`${id}-title`} tabIndex={-1} ref={heading} className="flex items-center gap-2 font-semibold outline-none">
          <CheckCircle2Icon className="size-4 text-success" aria-hidden="true" />
          Key created. Download the key file now.
        </h3>
        <p className="max-w-[75ch] text-muted-foreground">
          This is the only time you can download it. The private key was generated in this browser and Corfedo does not store it. If you
          lose the file, create a new key. Store it like a password.
        </p>
      </div>
      <p className="truncate font-mono text-code">{fileName}</p>
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" variant={downloaded ? 'outline' : 'default'} onClick={download}>
          <DownloadIcon />
          {downloaded ? 'Download again' : 'Download key file'}
        </Button>
        <Button type="button" variant="outline" onClick={() => (downloaded ? onDone() : setConfirming(true))}>
          Done
        </Button>
      </div>
      {confirming && (
        <ConfirmDialog
          title="Leave without the key file?"
          description={
            <p>
              The key will exist but nobody can use it, because its private key is only in this page. You can revoke it later from API keys.
            </p>
          }
          action="Leave without it"
          cancel="Stay and download"
          destructive
          onConfirm={onDone}
          onClose={() => setConfirming(false)}
        />
      )}
    </section>
  );
}
