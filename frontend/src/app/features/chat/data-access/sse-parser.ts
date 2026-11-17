export interface SseFrame {
  /** The `event:` name, or `message` when the frame has none. */
  readonly event: string;
  /** The `data:` lines joined with a line feed. */
  readonly data: string;
}

/** A frame (everything between two blank lines) may not be larger than this; a server that sends more is not ours. */
export const MAX_FRAME_CHARS = 1_000_000;

export class SseFrameTooLargeError extends Error {
  constructor() {
    super('The server sent an event that is too large.');
    this.name = 'SseFrameTooLargeError';
  }
}

/**
 * Turns the text of a server-sent-events stream into frames, however the text was cut into chunks (A7). Handles `\n`, `\r\n` and `\r` line
 * endings (also when a `\r\n` is split between two chunks), comment lines (`:`), `event:` and multi-line `data:`, and ignores `id:` and
 * `retry:`. Only text is parsed here: decoding bytes (and a character split across two chunks) is the stream reader's job.
 * A frame that never ends with a blank line is never delivered, as in the SSE specification.
 */
export class SseParser {
  private buffer = '';
  private startOfStream = true;
  private event = '';
  private data: string[] = [];
  private frameChars = 0;

  push(chunk: string): SseFrame[] {
    if (this.startOfStream && chunk.length > 0) {
      this.startOfStream = false;
      if (chunk.charCodeAt(0) === 0xfeff) {
        chunk = chunk.slice(1); // a byte order mark
      }
    }

    this.buffer += chunk;
    const frames: SseFrame[] = [];

    for (;;) {
      const end = this.findLineEnd();
      if (end === null) {
        break;
      }

      const line = this.buffer.slice(0, end.index);
      this.buffer = this.buffer.slice(end.index + end.length);
      const frame = this.line(line);
      if (frame !== null) {
        frames.push(frame);
      }
    }

    // A line that is still being received counts too: no newline must be needed to run out of patience.
    if (this.frameChars + this.buffer.length > MAX_FRAME_CHARS) {
      throw new SseFrameTooLargeError();
    }

    return frames;
  }

  /**
   * The text has ended. A carriage return that was waiting to see whether a line feed follows is a line ending after all (a stream that
   * uses a lone carriage return). What is left of an unfinished frame is dropped, as the SSE specification says.
   */
  end(): SseFrame[] {
    if (!this.buffer.endsWith('\r')) {
      return [];
    }

    const line = this.buffer.slice(0, -1);
    this.buffer = '';
    const frame = this.line(line);
    return frame === null ? [] : [frame];
  }

  /** The index and length of the first complete line ending in the buffer, or null. A lone `\r` at the very end waits: it may be half of `\r\n`. */
  private findLineEnd(): { index: number; length: number } | null {
    for (let i = 0; i < this.buffer.length; i++) {
      const char = this.buffer[i];
      if (char === '\n') {
        return { index: i, length: 1 };
      }

      if (char === '\r') {
        if (i + 1 >= this.buffer.length) {
          return null;
        }

        return { index: i, length: this.buffer[i + 1] === '\n' ? 2 : 1 };
      }
    }

    return null;
  }

  private line(line: string): SseFrame | null {
    if (line === '') {
      return this.dispatch();
    }

    if (line.startsWith(':')) {
      return null; // a comment (a keep-alive, say)
    }

    const colon = line.indexOf(':');
    const field = colon === -1 ? line : line.slice(0, colon);
    let value = colon === -1 ? '' : line.slice(colon + 1);
    if (value.startsWith(' ')) {
      value = value.slice(1);
    }

    this.frameChars += line.length + 1;
    if (this.frameChars > MAX_FRAME_CHARS) {
      throw new SseFrameTooLargeError();
    }

    if (field === 'event') {
      this.event = value;
    } else if (field === 'data') {
      this.data.push(value);
    }

    return null; // id, retry and unknown fields are ignored
  }

  private dispatch(): SseFrame | null {
    const frame =
      this.data.length > 0 ? { event: this.event || 'message', data: this.data.join('\n') } : null;
    this.event = '';
    this.data = [];
    this.frameChars = 0;
    return frame;
  }
}
