import { MAX_TOOL_CALLS_JSON_CHARS, MAX_TOOL_CALLS_SHOWN, parseToolCalls } from './tool-calls';

function callsOf(json: string | null | undefined) {
  const result = parseToolCalls(json);
  return result?.kind === 'calls' ? result : null;
}

describe('parseToolCalls (M6 A2: defensive, never raw argument text)', () => {
  it('reads a per-call row: tool, outcome and duration', () => {
    const json = '[{"tool":"search_files","outcome":"ok","ms":12,"args":{"nameQuery":12}}]';

    expect(parseToolCalls(json)).toEqual({
      kind: 'calls',
      calls: [{ tool: 'search_files', outcome: 'ok', ms: 12 }],
      more: 0,
    });
  });

  it('reads a per-turn row, which has a status and no duration', () => {
    const json =
      '[{"tool":"list_my_folders","status":"ok"},{"tool":"get_audit_stats","status":"denied"}]';

    expect(parseToolCalls(json)).toEqual({
      kind: 'calls',
      calls: [
        { tool: 'list_my_folders', outcome: 'ok', ms: null },
        { tool: 'get_audit_stats', outcome: 'denied', ms: null },
      ],
      more: 0,
    });
  });

  it.each([null, undefined, '', '   ', '[]'])('shows nothing for %j', (value) => {
    expect(parseToolCalls(value)).toBeNull();
  });

  it.each(['not json', '{"tool":"search_files"}', '"text"', '42', 'null', '[1,2', '[[]]', '[1]'])(
    'says the value is unreadable for %j, without throwing',
    (value) => {
      expect(parseToolCalls(value)).toEqual({ kind: 'unreadable' });
    },
  );

  it('says unreadable for a value that is too large, without parsing it', () => {
    const entry = ',{"tool":"a","outcome":"ok"}';
    const big = `[{"tool":"search_files","outcome":"ok","ms":1}${entry.repeat(MAX_TOOL_CALLS_JSON_CHARS)}]`;
    const spy = vi.spyOn(JSON, 'parse');

    expect(parseToolCalls(big)).toEqual({ kind: 'unreadable' });
    expect(spy).not.toHaveBeenCalled();
    spy.mockRestore();
  });

  it('maps an outcome outside the allow-list to "unknown", never echoing it', () => {
    const result = parseToolCalls(
      '[{"tool":"search_files","outcome":"<img src=x onerror=alert(1)>","ms":1},{"tool":"search_files","outcome":7,"ms":1},{"tool":"search_files","ms":1}]',
    );

    expect(result?.kind === 'calls' ? result.calls.map((c) => c.outcome) : []).toEqual([
      'unknown',
      'unknown',
      'unknown',
    ]);
    expect(JSON.stringify(result)).not.toContain('<img');
  });

  it('accepts exactly the outcomes ok, denied, error and running', () => {
    const json = JSON.stringify(
      ['ok', 'denied', 'error', 'running', 'OK', 'failed'].map((outcome) => ({
        tool: 'search_files',
        outcome,
      })),
    );

    expect(callsOf(json)?.calls.map((c) => c.outcome)).toEqual([
      'ok',
      'denied',
      'error',
      'running',
      'unknown',
      'unknown',
    ]);
  });

  it('keeps a tool name only when it is plain lowercase letters and underscores', () => {
    const json = JSON.stringify([
      { tool: 'get_document_info', outcome: 'ok' },
      { tool: '<b>x</b>', outcome: 'ok' },
      { tool: 'a'.repeat(41), outcome: 'ok' },
      { tool: 42, outcome: 'ok' },
      { outcome: 'ok' },
      { tool: '', outcome: 'ok' },
    ]);

    expect(callsOf(json)?.calls.map((c) => c.tool)).toEqual([
      'get_document_info',
      'unknown tool',
      'unknown tool',
      'unknown tool',
      'unknown tool',
      'unknown tool',
    ]);
  });

  it('keeps a duration only when it is a sensible number', () => {
    const json = JSON.stringify([
      { tool: 'search_files', outcome: 'ok', ms: 0 },
      { tool: 'search_files', outcome: 'ok', ms: 12.7 },
      { tool: 'search_files', outcome: 'ok', ms: -5 },
      { tool: 'search_files', outcome: 'ok', ms: '12' },
      { tool: 'search_files', outcome: 'ok', ms: 1e12 },
      { tool: 'search_files', outcome: 'ok', ms: null },
    ]);

    expect(callsOf(json)?.calls.map((c) => c.ms)).toEqual([0, 13, null, null, null, null]);
  });

  it('never carries the arguments or any other field', () => {
    const json =
      '[{"tool":"search_files","outcome":"ok","ms":3,"args":{"nameQuery":"secret word"},"note":"also secret"}]';

    expect(JSON.stringify(parseToolCalls(json))).not.toContain('secret');
    expect(Object.keys(callsOf(json)?.calls[0] ?? {})).toEqual(['tool', 'outcome', 'ms']);
  });

  it('shows at most a fixed number of calls and counts the rest', () => {
    const many = Array.from({ length: MAX_TOOL_CALLS_SHOWN + 5 }, () => ({
      tool: 'search_files',
      outcome: 'ok',
      ms: 1,
    }));

    const result = callsOf(JSON.stringify(many));

    expect(result?.more).toBe(5);
    expect(result?.calls).toHaveLength(MAX_TOOL_CALLS_SHOWN);
  });
});
