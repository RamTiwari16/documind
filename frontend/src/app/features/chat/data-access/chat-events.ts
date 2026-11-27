import type { AiCitation } from '../../../shared/api/models';
import type { SseFrame } from './sse-parser';

/**
 * The events of an answer (spec 4.5). `tool` (M6) reports a read-only tool call; the chat shows a fixed-word status line for it
 * and never the server's own text.
 */
export type ChatEvent =
  | {
      readonly type: 'meta';
      readonly intent: string;
      readonly model: string;
      readonly templateVersion: string;
    }
  | { readonly type: 'token'; readonly text: string }
  | { readonly type: 'tool'; readonly name: string; readonly status: string }
  | { readonly type: 'citations'; readonly citations: readonly AiCitation[] }
  | {
      readonly type: 'done';
      readonly tokensIn: number;
      readonly tokensOut: number;
      readonly fallbackUsed: boolean;
      readonly guardrailFlags: readonly string[];
      readonly messageId: string | null;
    }
  | { readonly type: 'error'; readonly code: string; readonly message: string };

/** The stream said something this client cannot read. Treated like an `error` event: what was streamed is discarded. */
export class ProtocolError extends Error {
  constructor(what: string) {
    super(what);
    this.name = 'ProtocolError';
  }
}

type Json = Record<string, unknown>;

const isObject = (value: unknown): value is Json =>
  typeof value === 'object' && value !== null && !Array.isArray(value);
const isString = (value: unknown): value is string => typeof value === 'string';
const isCount = (value: unknown): value is number =>
  typeof value === 'number' && Number.isFinite(value) && value >= 0;

/**
 * One frame to one event. An event name this client does not know is skipped (`null`), so the server can add events later. A known event
 * whose data is not what the contract says is a `ProtocolError`: guessing would put text on the screen that nobody checked.
 */
export function parseChatEvent(frame: SseFrame): ChatEvent | null {
  switch (frame.event) {
    case 'meta':
    case 'token':
    case 'tool':
    case 'citations':
    case 'done':
    case 'error':
      return build(frame.event, parseJson(frame));
    default:
      return null;
  }
}

function parseJson(frame: SseFrame): Json {
  let data: unknown;
  try {
    data = JSON.parse(frame.data);
  } catch {
    throw new ProtocolError(`The ${frame.event} event is not valid JSON.`);
  }

  if (!isObject(data)) {
    throw new ProtocolError(`The ${frame.event} event is not an object.`);
  }

  return data;
}

function build(
  type: 'meta' | 'token' | 'tool' | 'citations' | 'done' | 'error',
  data: Json,
): ChatEvent {
  switch (type) {
    case 'meta':
      if (
        isString(data['intent']) &&
        isString(data['model']) &&
        isString(data['templateVersion'])
      ) {
        return {
          type,
          intent: data['intent'],
          model: data['model'],
          templateVersion: data['templateVersion'],
        };
      }
      break;
    case 'token':
      if (isString(data['text'])) {
        return { type, text: data['text'] };
      }
      break;
    case 'tool':
      if (isString(data['name']) && isString(data['status'])) {
        return { type, name: data['name'], status: data['status'] };
      }
      break;
    case 'citations': {
      const list = data['citations'];
      if (Array.isArray(list) && list.every(isCitation)) {
        return {
          type,
          citations: list.map(({ n, documentId, fileName, page }) => ({
            n,
            documentId,
            fileName,
            page,
          })),
        };
      }
      break;
    }
    case 'done': {
      const flags = data['guardrailFlags'] ?? [];
      const messageId = data['messageId'] ?? null;
      if (
        isCount(data['tokensIn']) &&
        isCount(data['tokensOut']) &&
        typeof data['fallbackUsed'] === 'boolean' &&
        Array.isArray(flags) &&
        flags.every(isString) &&
        (messageId === null || isString(messageId))
      ) {
        return {
          type,
          tokensIn: data['tokensIn'],
          tokensOut: data['tokensOut'],
          fallbackUsed: data['fallbackUsed'],
          guardrailFlags: flags,
          messageId,
        };
      }
      break;
    }
    case 'error':
      if (isString(data['code']) && isString(data['message'])) {
        return { type, code: data['code'], message: data['message'] };
      }
      break;
  }

  throw new ProtocolError(`The ${type} event does not match the contract.`);
}

function isCitation(value: unknown): value is AiCitation {
  return (
    isObject(value) &&
    Number.isInteger(value['n']) &&
    isString(value['documentId']) &&
    isString(value['fileName']) &&
    isCount(value['page'])
  );
}
