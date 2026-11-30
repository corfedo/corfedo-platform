import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { AgentInstructions, Text } from './NodeDetails';

describe('trace details text', () => {
  it('wraps what a person or a model wrote, without a Wrap toggle', () => {
    const html = renderToStaticMarkup(
      <Text text={'I’ll search for the three repositories by name, then compare their shutdown paths.'} title="Model output" prose />,
    );
    expect(html).toContain('whitespace-pre-wrap');
    expect(html).not.toContain('overflow-x-auto');
    expect(html).not.toContain('Wrap</button>');
  });

  it('keeps the lines of a tool result unwrapped and offers to wrap them', () => {
    const html = renderToStaticMarkup(<Text text={'23  #![warn(rust_2018_idioms)]\n24'} title="Result" />);
    expect(html).toContain('overflow-x-auto');
    expect(html).not.toContain('whitespace-pre-wrap');
    expect(html).toMatch(/aria-pressed="false"[^>]*>.*Wrap<\/button>/);
  });
});

describe('trace details instructions', () => {
  it('names a subagent’s instructions and shows them with System prompt', () => {
    const html = renderToStaticMarkup(
      <AgentInstructions
        agent={{
          composition: 'last_level_subagent',
          includedSections: ['identity', 'output'],
          omittedSections: [{ id: 'delegation', reason: 'delegate unavailable' }],
          systemPrompt: '<identity>\nYou answer the delegating agent.\n</identity>',
        }}
      />,
    );
    expect(html).toContain('This subagent cannot hand work to further subagents.');
    expect(html).toContain('You answer the delegating agent.');
    expect(html).toContain('delegation (delegate unavailable)');
  });

  it('shows only the kind of instructions without System prompt', () => {
    const html = renderToStaticMarkup(
      <AgentInstructions agent={{ composition: 'main', includedSections: ['identity'], omittedSections: [] }} />,
    );
    expect(html).toContain('Same instructions as the main agent.');
    expect(html).not.toContain('System prompt');
  });
});
