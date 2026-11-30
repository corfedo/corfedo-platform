import { describe, expect, it } from 'vitest';
import type { BrowserDependencyProject, BrowserDependencyTreeRow } from '../../../api/generated';
import { gridRows, type LevelState } from './DependencyTree';
import { childKey, groupSegment, projectKey, rowSegment } from './model';

const row = (name: string, ordinal: number, requirements = 0): BrowserDependencyTreeRow => ({
  kind: 'Package',
  ecosystem: 'Npm',
  name,
  canonicalName: name,
  text: '1.0.0',
  path: 'package-lock.json',
  ordinal,
  requirements,
  cycle: false,
  contexts: [],
  uses: 1,
  files: 1,
});
const project: BrowserDependencyProject = {
  kind: 'Locked',
  path: 'package-lock.json',
  ecosystem: 'Npm',
  name: 'app',
  directory: '',
  files: [],
  direct: 2,
  total: 5,
  directPackages: 2,
  pathNotRecorded: 1,
  directnessUnknown: 0,
};
const top = projectKey('Locked', 'package-lock.json');
const level = (rows?: BrowserDependencyTreeRow[], more = false): LevelState => ({ rows, failed: false, more, failedMore: false });
const shown = (result: ReturnType<typeof gridRows>) =>
  result.rows.map((item) => `${item.level}:${'row' in item ? item.row.name : 'label' in item ? item.label : item.kind}`);

describe('dependency tree rows', () => {
  it('lists a project, its loaded top level with a row for the rest, and its groups', () => {
    const levels = new Map([[top, level([row('left', 1, 2), row('right', 2)], true)]]);
    const result = gridRows({ projects: [project], revision: 'r' }, new Set([top]), levels);
    expect(shown(result)).toEqual(['1:project', '2:left', '2:right', '2:more', '2:Transitive, path not recorded']);
    expect(result.reads.map((read) => read.parent)).toEqual([top]);
  });

  it('nests an expanded row with its requirements and reads that level with its path', () => {
    const left = childKey(top, rowSegment(row('left', 1)));
    const levels = new Map([
      [top, level([row('left', 1, 2), row('right', 2)])],
      [left, level()],
    ]);
    const result = gridRows({ projects: [project], revision: 'r', projectsMore: true }, new Set([top, left]), levels);
    expect(shown(result)).toEqual(['1:project', '2:left', '3:loading', '2:right', '2:Transitive, path not recorded', '1:moreProjects']);
    expect(result.reads.at(-1)).toEqual({
      parent: left,
      params: { revision: 'r', project: 'Locked', path: 'package-lock.json', parent: 1, ancestors: [] },
    });
  });

  it('shows the rows a filter gives without reading them, and only the groups the filter names', () => {
    const group = childKey(top, groupSegment('PathNotRecorded'));
    const result = gridRows(
      {
        projects: [project],
        revision: 'r',
        projectsMore: true,
        fixed: new Map([
          [top, [row('left', 1)]],
          [group, [row('orphan', 5)]],
        ]),
      },
      new Set([top, group]),
      new Map(),
    );
    expect(shown(result)).toEqual(['1:project', '2:left', '2:Transitive, path not recorded', '3:orphan']);
    expect(result.reads).toEqual([]);
  });
});
