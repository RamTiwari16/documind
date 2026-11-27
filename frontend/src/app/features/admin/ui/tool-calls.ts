/** Longer than this is not parsed at all: the server keeps the value small, so a longer one is not ours to interpret. */
export const MAX_TOOL_CALLS_JSON_CHARS = 4_000;
/** The most calls one row lists; the rest are only counted. */
export const MAX_TOOL_CALLS_SHOWN = 12;

const OUTCOMES: readonly string[] = ['ok', 'denied', 'error', 'running'];
const TOOL_NAME = /^[a-z_]{1,40}$/;
const MAX_MS = 3_600_000;

export interface ToolCallView {
  readonly tool: string;
  /** One of the fixed outcomes, or `unknown`. */
  readonly outcome: string;
  readonly ms: number | null;
}

export type ToolCallsResult =
  | { readonly kind: 'calls'; readonly calls: readonly ToolCallView[]; readonly more: number }
  | { readonly kind: 'unreadable' };

/**
 * The tool calls of an audit row (`toolCallsJson`): per call `{tool, outcome, ms, args}`, per chat turn `{tool, status}`. Only the tool
 * name (plain letters), the outcome (a fixed list) and the duration are read; the arguments and anything else are never kept. `null`
 * means there is nothing to show; a value that cannot be read says so instead of breaking the page.
 */
export function parseToolCalls(json: string | null | undefined): ToolCallsResult | null {
  if (json === null || json === undefined || json.trim() === '') {
    return null;
  }

  if (json.length > MAX_TOOL_CALLS_JSON_CHARS) {
    return { kind: 'unreadable' };
  }

  let value: unknown;
  try {
    value = JSON.parse(json);
  } catch {
    return { kind: 'unreadable' };
  }

  if (!Array.isArray(value)) {
    return { kind: 'unreadable' };
  }

  if (value.length === 0) {
    return null;
  }

  const calls: ToolCallView[] = [];
  for (const item of value as unknown[]) {
    if (typeof item !== 'object' || item === null || Array.isArray(item)) {
      return { kind: 'unreadable' };
    }

    if (calls.length < MAX_TOOL_CALLS_SHOWN) {
      calls.push(toCall(item as Record<string, unknown>));
    }
  }

  return { kind: 'calls', calls, more: value.length - calls.length };
}

function toCall(item: Record<string, unknown>): ToolCallView {
  const tool = item['tool'];
  const outcome = item['outcome'] ?? item['status'];
  const ms = item['ms'];
  return {
    tool: typeof tool === 'string' && TOOL_NAME.test(tool) ? tool : 'unknown tool',
    outcome: typeof outcome === 'string' && OUTCOMES.includes(outcome) ? outcome : 'unknown',
    ms:
      typeof ms === 'number' && Number.isFinite(ms) && ms >= 0 && ms <= MAX_MS
        ? Math.round(ms)
        : null,
  };
}
