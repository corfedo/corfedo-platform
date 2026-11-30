import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { LastCheck } from './parts';

const text = (html: string) => html.replace(/<[^>]+>/g, '');
const checked = { lastCheckedAt: new Date().toISOString(), failedAtLatestCommit: false };

describe('last check', () => {
  it('says a repository checked without a commit or a failure has no commits yet', () => {
    expect(text(renderToStaticMarkup(<LastCheck check={{ ...checked, lastSeenCommit: null, lastCheckFailure: null }} />))).toMatch(
      /^No commits yet · /,
    );
    expect(text(renderToStaticMarkup(<LastCheck check={{ ...checked, lastSeenCommit: null, lastCheckFailure: 'NotFound' }} />))).toContain(
      'Not found',
    );
    expect(
      text(renderToStaticMarkup(<LastCheck check={{ ...checked, lastSeenCommit: 'a'.repeat(40), lastCheckFailure: null }} />)),
    ).not.toContain('No commits');
    expect(
      text(
        renderToStaticMarkup(
          <LastCheck check={{ lastCheckedAt: null, lastSeenCommit: null, lastCheckFailure: null, failedAtLatestCommit: false }} />,
        ),
      ),
    ).toBe('Not checked yet');
  });
});
