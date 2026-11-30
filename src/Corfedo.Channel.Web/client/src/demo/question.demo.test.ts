import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ContextReference } from '../components/corfedo/Context';
import { keepQuestion, takeQuestion } from './question';

describe('message kept across the sign-in for AI', () => {
  let stored: Map<string, string>;
  beforeEach(() => {
    stored = new Map();
    vi.stubGlobal('sessionStorage', {
      getItem: (key: string) => stored.get(key) ?? null,
      setItem: (key: string, value: string) => stored.set(key, value),
      removeItem: (key: string) => stored.delete(key),
    });
  });
  afterEach(() => vi.unstubAllGlobals());

  const search: ContextReference = {
    source: 'search:["route repo:axum"]',
    kind: 'search',
    label: 'route repo:axum',
    title: 'Search: route repo:axum',
    target: { kind: 'search', text: 'route repo:axum', caseSensitive: false, label: 'route repo:axum' },
  };

  it('is taken once with its references', () => {
    keepQuestion({ text: 'How does axum route a request?', references: [search] });
    expect(takeQuestion()).toEqual({ text: 'How does axum route a request?', references: [search] });
    expect(takeQuestion()).toBeUndefined();
  });

  it('keeps references without text', () => {
    keepQuestion({ text: '', references: [search] });
    expect(takeQuestion()).toEqual({ text: '', references: [search] });
  });

  it('is absent without a kept message', () => expect(takeQuestion()).toBeUndefined());
});
