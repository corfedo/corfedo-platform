import { WrenchIcon } from 'lucide-react';
import { describe, expect, it } from 'vitest';
import { isCoreTool, profileTools, toolIcon, toolLabel } from './tools';

describe('core tools', () => {
  it('names core tools for people and keeps the names of the caller’s tools', () => {
    expect(toolLabel('search_code')).toBe('Search code');
    expect(toolLabel('open_editor')).toBe('open_editor');
    expect(isCoreTool('run_script')).toBe(true);
    expect(isCoreTool('open_editor')).toBe(false);
    expect(toolIcon('open_editor')).toBe(WrenchIcon);
    expect(toolIcon('read_file')).not.toBe(WrenchIcon);
  });

  it('lets a profile choose every tool but list_repositories', () => {
    expect(profileTools.map((tool) => tool.name)).not.toContain('list_repositories');
    expect(profileTools.map((tool) => tool.name)).toContain('delegate');
  });

  it('offers the file tools through the Files switch, which is no tool of a run', () => {
    expect(profileTools.map((tool) => tool.name).slice(-3)).toEqual(['run_script', 'files', 'delegate']);
    expect(profileTools.map((tool) => tool.name)).not.toContain('files_write');
    expect(profileTools.map((tool) => tool.name)).not.toContain('return_artifact');
    expect(toolLabel('files')).toBe('Write files');
    expect(isCoreTool('files')).toBe(false);
    expect(isCoreTool('files_write')).toBe(true);
    expect(isCoreTool('return_artifact')).toBe(true);
  });
});
