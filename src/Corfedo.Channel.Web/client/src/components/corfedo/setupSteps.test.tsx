import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { BeforeYouStart, DoneSetupStep, SetupPath } from './SetupSteps';

const phases = ['Create the Slack app', 'Add it to your Slack workspace'];
/** Each phase's `li` as rendered, in order. */
const items = (current: number) => renderToStaticMarkup(<SetupPath phases={phases} current={current} />).match(/<li.*?<\/li>/g) ?? [];

describe('setup path', () => {
  it('is an ordered list named Setup progress with one item per phase', () => {
    const html = renderToStaticMarkup(<SetupPath phases={phases} current={0} />);
    expect(html).toMatch(/^<ol[^>]*aria-label="Setup progress"/);
    expect(items(0)).toHaveLength(2);
    expect(html.indexOf(phases[0])).toBeLessThan(html.indexOf(phases[1]));
  });

  it('marks the first phase as current and nothing as done on the first phase', () => {
    const [first, second] = items(0);
    expect(first).toContain('aria-current="step"');
    expect(second).not.toContain('aria-current');
    expect(first + second).not.toContain('Done');
  });

  it('marks the first phase as done and the second as current on the second phase', () => {
    const [first, second] = items(1);
    expect(first).not.toContain('aria-current');
    expect(first).toMatch(/Done: <\/span>Create the Slack app/);
    expect(second).toContain('aria-current="step"');
    expect(second).not.toContain('Done');
  });
});

describe('done setup step', () => {
  const html = renderToStaticMarkup(<DoneSetupStep number={2} title="Name the app" value="Corfedo Ops" />);

  it('is the numbered heading, read as done, with a check before its value', () => {
    expect(html).toMatch(/<h2[^>]*><span class="sr-only">Done: <\/span><span[^>]*>2\.<\/span> Name the app<\/h2>/);
    expect(html).toMatch(/<\/h2><p[^>]*><svg[^>]*aria-hidden="true"[^>]*>.*<\/svg><span[^>]*>Corfedo Ops<\/span><\/p>/);
  });

  it('has no controls', () => {
    expect(html).not.toMatch(/<(button|a|input)\b/);
  });
});

describe('before you start', () => {
  it('lists what the reader needs under its heading', () => {
    const html = renderToStaticMarkup(<BeforeYouStart items={['Permission to create apps in your Slack workspace.']} />);
    expect(html).toMatch(/<h2[^>]*>Before you start<\/h2><ul[^>]*><li>Permission to create apps in your Slack workspace\.<\/li><\/ul>/);
  });

  it('puts its sentence between the heading and the list', () => {
    const html = renderToStaticMarkup(
      <BeforeYouStart intro="You or an administrator need the following." items={['Access to the admin center.']} />,
    );
    expect(html).toMatch(
      /<h2[^>]*>Before you start<\/h2><p[^>]*>You or an administrator need the following\.<\/p><ul[^>]*><li>Access to the admin center\.<\/li><\/ul>/,
    );
  });
});
