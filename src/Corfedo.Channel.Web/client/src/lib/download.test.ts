import { describe, expect, it } from 'vitest';
import { attachmentName } from './download';

const response = (disposition?: string) => new Response(null, { headers: disposition ? { 'Content-Disposition': disposition } : {} });

describe('attachmentName', () => {
  it('prefers the encoded name, then the plain one, then the fallback', () => {
    expect(attachmentName(response(`attachment; filename=corfedo-teams.zip; filename*=UTF-8''corfedo%20teams.zip`), 'x.zip')).toBe(
      'corfedo teams.zip',
    );
    expect(attachmentName(response('attachment; filename="corfedo-teams.zip"'), 'x.zip')).toBe('corfedo-teams.zip');
    expect(attachmentName(response(), 'x.zip')).toBe('x.zip');
    expect(attachmentName(response(`attachment; filename=plain.zip; filename*=UTF-8''%E0%A4%A`), 'x.zip')).toBe('plain.zip');
  });
});
