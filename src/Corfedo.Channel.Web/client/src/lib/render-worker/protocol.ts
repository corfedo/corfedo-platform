import type { Root } from 'hast';
import type { RoleTokens, TokenChunk } from '@/lib/syntax/roleTokens';

/** A job of the shared pool and its result. */
export type RenderJob = { kind: 'tokens'; code: string; language: string } | { kind: 'document'; text: string };
export type RenderResults = { tokens: RoleTokens; document: Root };
export type RenderResult<J extends RenderJob> = RenderResults[J['kind']];

/** The tokens of a whole file, run on a dedicated worker that posts each chunk as it completes. */
export type FileTokensJob = { kind: 'fileTokens'; code: string; language: string };

/** Loads the document formatter before the first document job, so that job does not wait for its code. It has no reply. */
export type PreloadRequest = { preload: 'document' };

export type JobRequest = { id: number; job: RenderJob | FileTokensJob };
export type WorkerRequest = JobRequest | PreloadRequest;
export type WorkerReply = { id: number } & (
  { result: RenderResults[RenderJob['kind']] } | { chunk: TokenChunk } | { done: true } | { error: string }
);
