import { describe, expect, it } from 'vitest';
import { progressParts } from './maskingProgress';

describe('credential masking progress', () => {
  it('is omitted when every repository is current', () => {
    expect(progressParts({ current: '12', total: '12', pending: 0, failed: 0, paused: 0 })).toBeUndefined();
  });

  it('names done, waiting, failed and paused repositories, leaving out the empty counts', () => {
    expect(progressParts({ current: 1204, total: '1250', pending: 37, failed: '6', paused: 3 })).toEqual({
      done: 'Updating repositories: 1,204 of 1,250 done.',
      pending: '37 waiting or in progress',
      failed: '6 failed',
      paused: '3 paused',
    });
    expect(progressParts({ current: 0, total: 2, pending: 0, failed: 0, paused: 2 })).toEqual({
      done: 'Updating repositories: 0 of 2 done.',
      pending: undefined,
      failed: undefined,
      paused: '2 paused',
    });
  });
});
