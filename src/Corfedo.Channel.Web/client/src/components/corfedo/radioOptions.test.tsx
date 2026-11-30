import { describe, expect, it, vi } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { RadioOptions, type RadioOption } from './RadioOptions';

// The group's change handler, so a test can choose an option without a browser.
const group = vi.hoisted(() => ({ choose: (_value: string) => {} }));
vi.mock('@/components/ui/radio-group', async (original) => {
  const ui = await original<typeof import('@/components/ui/radio-group')>();
  const RadioGroup: typeof ui.RadioGroup = (props) => {
    group.choose = props.onValueChange ?? group.choose;
    return <ui.RadioGroup {...props} />;
  };
  return { ...ui, RadioGroup };
});

type Mode = 'All' | 'Only' | 'None';
const options: RadioOption<Mode>[] = [
  { value: 'All', title: 'All repositories', line: 'Including repositories added later.', content: <p>Every repository</p> },
  { value: 'Only', title: 'Selected repositories', content: <p>Repository picker</p> },
  { value: 'None', title: 'No repositories' },
];
const render = (value: Mode | undefined, onValueChange: (value: Mode) => void = () => undefined) =>
  renderToStaticMarkup(<RadioOptions label="Repositories" options={options} value={value} onValueChange={onValueChange} />);

describe('radio options', () => {
  it('names the group and labels each radio with its title and line', () => {
    const html = render('All');
    expect(html).toMatch(/role="radiogroup"[^>]*aria-label="Repositories"|aria-label="Repositories"[^>]*role="radiogroup"/);
    expect(html.match(/role="radio"/g)).toHaveLength(3);
    expect(html).toMatch(
      /<label[^>]*><button[^>]*role="radio"[^>]*aria-checked="true"[^>]*value="All".*?All repositories.*?Including repositories added later\..*?<\/label>/,
    );
  });

  it('shows content only for the chosen option, directly under it', () => {
    const html = render('Only');
    expect(html).toContain('Repository picker');
    expect(html).not.toContain('Every repository');
    expect(html.indexOf('Repository picker')).toBeGreaterThan(html.indexOf('Selected repositories'));
    expect(html.indexOf('Repository picker')).toBeLessThan(html.indexOf('No repositories'));
    expect(render('None')).not.toMatch(/Repository picker|Every repository/);
  });

  it('chooses no option and shows no content without a value', () => {
    const html = render(undefined);
    expect(html.match(/role="radio"/g)).toHaveLength(3);
    expect(html).not.toContain('aria-checked="true"');
    expect(html).not.toMatch(/Repository picker|Every repository/);
    const chosen: Mode[] = [];
    render(undefined, (value) => chosen.push(value));
    group.choose('None');
    expect(chosen).toEqual(['None']);
  });

  it('reports the option that is chosen', () => {
    const chosen: Mode[] = [];
    render('All', (value) => chosen.push(value));
    group.choose('Only');
    expect(chosen).toEqual(['Only']);
  });
});
