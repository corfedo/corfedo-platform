import { describe, expect, it } from 'vitest';
import { aiSignIn } from './demo';

const visitor = { connectionId: '0b6f5c64-0f3c-4a35-9a3f-3c3c0a4b1d11', label: 'Demo', kind: 'Oidc' as const };
const github = { connectionId: '7d0c8f0e-55a8-4a43-8a5e-2f0e8f1a6b22', label: 'GitHub', kind: 'Oidc' as const };
const operator = { connectionId: '3e9a1c27-6b4d-4f0e-9c58-1d2b7a8e4f33', label: 'Operator', kind: 'Oidc' as const };

describe('AI sign-in offer', () => {
  it('offers the AI sign-in method to an anonymous visitor wherever it is listed', () =>
    expect(aiSignIn([visitor, operator, github], visitor.connectionId, 'GitHub')).toEqual({ offered: github }));

  it('names the AI sign-in method a visitor already signed in with instead of offering another method', () =>
    expect(aiSignIn([visitor, github, operator], github.connectionId, 'GitHub')).toEqual({ signedIn: github }));

  it('offers the AI sign-in method to a visitor signed in with another method', () =>
    expect(aiSignIn([visitor, github, operator], operator.connectionId, 'GitHub')).toEqual({ offered: github }));

  it('offers nothing when the workspace lists no AI sign-in method', () =>
    expect(aiSignIn([visitor, operator], visitor.connectionId, 'GitHub')).toBeUndefined());

  it('offers nothing when the build names no AI sign-in method', () =>
    expect(aiSignIn([visitor, github], visitor.connectionId, '')).toBeUndefined());
});
