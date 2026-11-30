import { describe, expect, it } from 'vitest';
import { jsonRows, parseJsonContainer } from './jsonTable';

describe('JSON as table rows', () => {
  it('parses only objects and arrays', () => {
    expect(parseJsonContainer(' {"a":1}')).toEqual({ a: 1 });
    expect(parseJsonContainer('[1]')).toEqual([1]);
    expect(parseJsonContainer('"text"')).toBeUndefined();
    expect(parseJsonContainer('42')).toBeUndefined();
    expect(parseJsonContainer('{"cut": "arg')).toBeUndefined();
  });

  it('turns fields and items into rows in order, keeping strings as written', () => {
    expect(jsonRows({ path: 'src/A.cs', start: 10, regex: false, revision: null, lines: [3, 'x'] })).toEqual([
      { key: 'path', kind: 'string', text: 'src/A.cs' },
      { key: 'start', kind: 'number', text: '10' },
      { key: 'regex', kind: 'boolean', text: 'false' },
      { key: 'revision', kind: 'null', text: 'null' },
      {
        key: 'lines',
        kind: 'array',
        rows: [
          { key: '0', kind: 'number', text: '3' },
          { key: '1', kind: 'string', text: 'x' },
        ],
      },
    ]);
  });

  it('expands strings that hold JSON objects or arrays at any depth', () => {
    const answer = JSON.stringify({ answer: 'Line one\nline two', sources: [{ path: 'a' }] });
    expect(jsonRows({ result: JSON.stringify({ inner: answer }) })).toEqual([
      {
        key: 'result',
        kind: 'object',
        rows: [
          {
            key: 'inner',
            kind: 'object',
            rows: [
              { key: 'answer', kind: 'string', text: 'Line one\nline two' },
              { key: 'sources', kind: 'array', rows: [{ key: '0', kind: 'object', rows: [{ key: 'path', kind: 'string', text: 'a' }] }] },
            ],
          },
        ],
      },
    ]);
    expect(jsonRows({ text: '{not json' })).toEqual([{ key: 'text', kind: 'string', text: '{not json' }]);
  });
});
