import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { BrowserError } from '../../api/http';
import type { WriteAction } from '../../app/writeAction';
import { TooltipProvider } from '@/components/ui/tooltip';
import { DialogSetting, SelectSetting, SettingRow, SettingRows, type SettingSave } from './SettingRows';

const options = [
  { value: 'Inherit', label: 'Default (on)' },
  { value: 'Enabled', label: 'On' },
  { value: 'Disabled', label: 'Off' },
] as const;
type Choice = (typeof options)[number]['value'];
const idle: SettingSave<Choice> = { mutate: () => undefined, reset: () => undefined, isPending: false, isError: false, error: null };

function render(write: WriteAction, save: SettingSave<Choice> = idle, failure?: string) {
  return renderToStaticMarkup(
    <TooltipProvider>
      <SettingRows>
        <SelectSetting
          name="Personal API keys"
          description="People can create their own API keys."
          value="Enabled"
          options={options}
          write={write}
          save={save}
          failure={failure}
        />
      </SettingRows>
    </TooltipProvider>,
  );
}

describe('setting row', () => {
  const render = (saved: boolean) =>
    renderToStaticMarkup(
      <SettingRows>
        <SettingRow name="Key lifetimes" value="Personal keys up to 90 days" saved={saved} action={<button type="button">Change</button>} />
      </SettingRows>,
    );

  it('says Saved on the name line and renders the value as without it', () => {
    const html = render(true),
      plain = render(false);
    const name = html.slice(0, html.indexOf('</dt>'));
    expect(name).toContain('Key lifetimes');
    expect(name).toMatch(/<span role="status"[^>]*>.*Saved<\/span>$/);
    expect(plain).not.toContain('Saved');
    expect(html.slice(html.indexOf('</dt>'))).toBe(plain.slice(plain.indexOf('</dt>')));
  });
});

describe('select setting', () => {
  it('offers the choices with the saved one selected', () => {
    const html = render({ disabled: false });
    expect(html).toContain('aria-label="Personal API keys"');
    expect(html).toMatch(/<option[^>]*value="Enabled"[^>]*selected/);
    expect(html).not.toMatch(/<select[^>]* disabled=""/);
  });

  it('shows the choice being saved while the save is pending', () => {
    const html = render({ disabled: false }, { ...idle, isPending: true, variables: 'Disabled' });
    expect(html).toMatch(/<option[^>]*value="Disabled"[^>]*selected/);
    expect(html).toMatch(/<select[^>]* disabled=""/);
  });

  it('disables the select with the reason when writes are refused', () => {
    const html = render({ disabled: true, reason: 'Not available in the public demo.' });
    expect(html).toMatch(/<select[^>]* disabled=""/);
    expect(html).toContain('tabindex="0"');
  });

  it('shows the choice as text to readers who cannot change it', () => {
    const html = render({ disabled: true });
    expect(html).not.toContain('<select');
    expect(html).toContain('>On</span>');
  });

  it('shows a failed save in its own row', () => {
    const html = render({ disabled: false }, { ...idle, isError: true, error: new Error('Not available in the public demo.') });
    const row = html.slice(html.indexOf('Personal API keys'));
    expect(row).toContain('role="alert"');
    expect(row).toContain('The setting was not saved');
    expect(render({ disabled: false }, { ...idle, isError: true, error: new Error('Refused') }, 'The schedule was not saved')).toContain(
      'The schedule was not saved',
    );
  });

  it('says the settings changed when the save was refused for a stale revision', () => {
    const html = render(
      { disabled: false },
      { ...idle, isError: true, error: new BrowserError(409, 'revision_changed', 'The connection changed.') },
      'The schedule was not saved',
    );
    expect(html).toContain('Settings changed since you opened this page');
    expect(html).toContain('The page now shows the current settings.');
    expect(html).not.toContain('The schedule was not saved');
  });
});

describe('dialog setting', () => {
  const render = (writable: boolean) =>
    renderToStaticMarkup(
      <SettingRows>
        <DialogSetting
          name="Key lifetimes"
          value="Personal keys up to 90 days"
          label="Change key lifetimes"
          writable={writable}
          dialog={() => <p>Dialog</p>}
        />
      </SettingRows>,
    );

  it('offers Change where the setting can be changed, with the dialog closed', () => {
    const html = render(true);
    expect(html).toContain('aria-label="Change key lifetimes"');
    expect(html).toContain('>Change</button>');
    expect(html).not.toContain('Dialog');
  });

  it('shows only the value where the setting cannot be changed', () => {
    const html = render(false);
    expect(html).toContain('Personal keys up to 90 days');
    expect(html).not.toContain('<button');
  });
});
