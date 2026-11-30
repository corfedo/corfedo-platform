import { describe, expect, it } from 'vitest';
import { settingUp } from './appSetup';

describe('settingUp', () => {
  it('holds for an own app no integration ever used, whether its setup is finished or not', () => {
    expect(settingUp({ kind: 'Tenant', status: 'Draft' }, { everUsed: false })).toBe(true);
    expect(settingUp({ kind: 'Tenant', status: 'Ready' }, { everUsed: false })).toBe(true);
  });

  it('ends once an integration used the app, a removed one too', () => {
    expect(settingUp({ kind: 'Tenant', status: 'Ready' }, { everUsed: true })).toBe(false);
    expect(settingUp({ kind: 'Tenant', status: 'Draft' }, { everUsed: true })).toBe(false);
  });

  it('is unknown until the use of an own app that is not disabled is known', () => {
    expect(settingUp({ kind: 'Tenant', status: 'Ready' }, {})).toBeUndefined();
    expect(settingUp({ kind: 'Tenant', status: 'Draft' }, {})).toBeUndefined();
  });

  it('never holds for a disabled app or an app provided by Corfedo', () => {
    expect(settingUp({ kind: 'Tenant', status: 'Disabled' }, {})).toBe(false);
    expect(settingUp({ kind: 'Tenant', status: 'Disabled' }, { everUsed: false })).toBe(false);
    expect(settingUp({ kind: 'Deployment', status: 'Ready' }, { everUsed: false })).toBe(false);
  });
});
