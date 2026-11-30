import { describe, expect, it } from 'vitest';
import { languageIconFile, languageName } from './languages';
import { highlightLanguages } from './syntax/languages';

describe('languages', () => {
  it('names every highlighted label and shows unknown labels as reported', () => {
    for (const label of highlightLanguages) expect(languageName(label)).not.toBe(label);
    expect(languageName('gitattributes')).toBe('Git attributes');
    expect(languageIconFile('mermaid')).toBe('x.mmd');
    expect(languageName('klingon')).toBe('klingon');
  });
});
