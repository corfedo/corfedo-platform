import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import type { SearchDiagnostics } from '../model';
import { duration, QueryTime } from './Diagnostics';
import { TooltipProvider } from '@/components/ui/tooltip';

const diagnostics: SearchDiagnostics = {
  phases: { prepareUs: 300, executeUs: 1_110_000, completeUs: 200, totalUs: 1_110_500 },
  groups: [
    {
      index: 0,
      repositories: 1,
      attempts: [
        { nodeId: 'node-y', outcome: 'Unavailable', leaseUs: 700, gatewayQueueUs: 0, callUs: 900 },
        { nodeId: 'node-a', outcome: 'Ok', leaseUs: 300, gatewayQueueUs: 10, callUs: 20_000, engineQueueUs: 2, engineComputeUs: 19_000 },
      ],
    },
    {
      index: 1,
      repositories: 2,
      attempts: [
        {
          nodeId: 'node-x',
          outcome: 'Ok',
          leaseUs: 5,
          gatewayQueueUs: 10,
          callUs: 1_110_000,
          engineQueueUs: 40,
          engineComputeUs: 1_100_000,
        },
      ],
    },
  ],
};

describe('search diagnostics', () => {
  it('formats microseconds for small and large values and marks missing engine times', () => {
    expect([duration(400), duration(1_250), duration(42_400), duration(1_500_000), duration(undefined)]).toEqual([
      '<1 ms',
      '1.3 ms',
      '42 ms',
      '1.50 s',
      '—',
    ]);
  });
  it('shows only the query time without diagnostics', () => {
    expect(renderToStaticMarkup(<QueryTime label="64 ms" elapsedMs={64} />)).toBe('<span class="tabular">64 ms</span>');
  });
  it('opens to phases, overhead and every attempt with the slowest group first', () => {
    const html = renderToStaticMarkup(
      <TooltipProvider>
        <QueryTime label="1.12 s" elapsedMs={1_120} diagnostics={diagnostics} defaultOpen />
      </TooltipProvider>,
    );
    expect(html).toContain('Server total');
    expect(html).toContain('Network and browser</dt><dd>9.5 ms');
    expect(html.indexOf('Group 2')).toBeLessThan(html.indexOf('Group 1'));
    expect(html.indexOf('node-y')).toBeLessThan(html.indexOf('node-a'));
    expect(html).toContain('Unavailable');
    // Transport is the call less the engine's queue and compute: 1110 ms − 40 µs − 1100 ms.
    expect(html).toContain('Engine compute 1.10 s, Transport 10.0 ms');
    // A failed call without engine timings stays one part.
    expect(html).toContain('Connection lease &lt;1 ms, Call without engine timings &lt;1 ms');
  });
  it('keeps the timings collapsed until opened', () => {
    const html = renderToStaticMarkup(<QueryTime label="1.12 s" elapsedMs={1_120} diagnostics={diagnostics} />);
    expect(html).toContain('1.12 s');
    expect(html).not.toContain('Server total');
  });
});
