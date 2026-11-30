import type { RoleTokens } from '@/lib/syntax/roleTokens';
import type { WorkerReply, WorkerRequest } from './protocol';

/*
 * The render worker: runs one job at a time for the shared pool, or one file's tokens for a dedicated worker. Libraries load on the
 * first job of a kind that needs them, the document formatter earlier when the pool preloads it. Token buffers are transferred, not copied.
 */
const post = (reply: WorkerReply, tokens?: RoleTokens) =>
  self.postMessage(reply, { transfer: tokens ? [tokens.index.buffer, tokens.flat.buffer] : [] });

self.onmessage = async ({ data }: MessageEvent<WorkerRequest>) => {
  // A failed preload leaves the formatter to load with the first document job.
  if ('preload' in data) {
    import('./document').catch(() => {});
    return;
  }
  const { id, job } = data;
  try {
    if (job.kind === 'fileTokens') {
      const { fileTokenChunks } = await import('./highlight');
      for await (const chunk of fileTokenChunks(job.code, job.language)) post({ id, chunk }, chunk);
      post({ id, done: true });
    } else if (job.kind === 'tokens') {
      const { highlightTokens } = await import('./highlight');
      const result = await highlightTokens(job.code, job.language);
      post({ id, result }, result);
    } else {
      const { documentTree } = await import('./document');
      post({ id, result: documentTree(job.text) });
    }
  } catch (error) {
    post({ id, error: String(error) });
  }
};
