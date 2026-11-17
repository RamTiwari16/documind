import { MAX_FRAME_CHARS, SseFrame, SseFrameTooLargeError, SseParser } from './sse-parser';

const SAMPLE =
  'event: meta\ndata: {"intent":"document_question","model":"m","templateVersion":"qa.v1"}\n\n' +
  'event: token\ndata: {"text":"Hello "}\n\n' +
  'event: token\ndata: {"text":"wörld 👋 नमस्ते"}\n\n' +
  'event: citations\ndata: {"citations":[{"n":1,"documentId":"d","fileName":"a.pdf","page":2}]}\n\n' +
  'event: done\ndata: {"tokensIn":10,"tokensOut":5,"fallbackUsed":false,"guardrailFlags":[]}\n\n';

const EXPECTED: SseFrame[] = [
  { event: 'meta', data: '{"intent":"document_question","model":"m","templateVersion":"qa.v1"}' },
  { event: 'token', data: '{"text":"Hello "}' },
  { event: 'token', data: '{"text":"wörld 👋 नमस्ते"}' },
  {
    event: 'citations',
    data: '{"citations":[{"n":1,"documentId":"d","fileName":"a.pdf","page":2}]}',
  },
  { event: 'done', data: '{"tokensIn":10,"tokensOut":5,"fallbackUsed":false,"guardrailFlags":[]}' },
];

function parseInChunks(text: string, chunks: string[]): SseFrame[] {
  expect(chunks.join('')).toBe(text); // the test's own cutting must lose nothing
  const parser = new SseParser();
  return [...chunks.flatMap((chunk) => parser.push(chunk)), ...parser.end()];
}

/** A small deterministic generator, so a failing split can be reproduced. */
function random(seed: number): () => number {
  let state = seed;
  return () => {
    state = (state * 1664525 + 1013904223) % 4294967296;
    return state / 4294967296;
  };
}

describe('SseParser', () => {
  it('parses a stream delivered in one piece', () => {
    expect(new SseParser().push(SAMPLE)).toEqual(EXPECTED);
  });

  it('gives the same frames when the text is cut at every single position', () => {
    for (let cut = 0; cut <= SAMPLE.length; cut++) {
      expect(parseInChunks(SAMPLE, [SAMPLE.slice(0, cut), SAMPLE.slice(cut)])).toEqual(EXPECTED);
    }
  });

  it('gives the same frames one character at a time', () => {
    expect(parseInChunks(SAMPLE, Array.from(SAMPLE))).toEqual(EXPECTED);
  });

  it('gives the same frames for 300 random cuttings', () => {
    const next = random(42);
    for (let run = 0; run < 300; run++) {
      const chunks: string[] = [];
      for (let at = 0; at < SAMPLE.length;) {
        const size = 1 + Math.floor(next() * 40);
        chunks.push(SAMPLE.slice(at, at + size));
        at += size;
      }

      expect(parseInChunks(SAMPLE, chunks)).toEqual(EXPECTED);
    }
  });

  it.each([
    ['CRLF', '\r\n'],
    ['CR', '\r'],
  ])('reads %s line endings, however they are cut', (_name, eol) => {
    const text = SAMPLE.replaceAll('\n', eol);

    expect(parseInChunks(text, [text])).toEqual(EXPECTED);
    expect(parseInChunks(text, Array.from(text))).toEqual(EXPECTED);
    for (let cut = 0; cut <= text.length; cut++) {
      expect(parseInChunks(text, [text.slice(0, cut), text.slice(cut)])).toEqual(EXPECTED);
    }
  });

  it('joins several data lines with a line feed', () => {
    expect(new SseParser().push('event: x\ndata: one\ndata: two\ndata:\ndata: four\n\n')).toEqual([
      { event: 'x', data: 'one\ntwo\n\nfour' },
    ]);
  });

  it('calls a frame without an event name "message", and accepts data with or without the space after the colon', () => {
    expect(new SseParser().push('data: a\n\ndata:b\n\n')).toEqual([
      { event: 'message', data: 'a' },
      { event: 'message', data: 'b' },
    ]);
  });

  it('ignores comments, id, retry and unknown fields', () => {
    const text = ': keep-alive\nid: 7\nretry: 1000\nweird: x\nevent: token\ndata: {"text":"a"}\n\n';

    expect(new SseParser().push(text)).toEqual([{ event: 'token', data: '{"text":"a"}' }]);
  });

  it('does not deliver a frame that has no data (a comment on its own, a stray blank line)', () => {
    expect(new SseParser().push(': ping\n\n\n\nevent: x\n\n')).toEqual([]);
  });

  it('does not deliver a frame that never ends with a blank line', () => {
    const parser = new SseParser();

    expect(parser.push('event: token\ndata: {"text":"cut off"}\n')).toEqual([]);
  });

  it("does not let one frame's event name leak into the next", () => {
    expect(new SseParser().push('event: a\ndata: 1\n\ndata: 2\n\n')).toEqual([
      { event: 'a', data: '1' },
      { event: 'message', data: '2' },
    ]);
  });

  it('skips a byte order mark at the start of the stream', () => {
    expect(new SseParser().push('﻿event: x\ndata: 1\n\n')).toEqual([{ event: 'x', data: '1' }]);
  });

  it("keeps multi-byte characters intact (decoding them is the reader's job, so they arrive whole)", () => {
    const text = 'event: token\ndata: {"text":"😀 🇮🇳 é"}\n\n';

    expect(parseInChunks(text, [...text])[0].data).toBe('{"text":"😀 🇮🇳 é"}');
  });

  describe('a server that never stops', () => {
    it('throws for a frame over the size limit, however it is cut', () => {
      const parser = new SseParser();
      const line = `data: ${'x'.repeat(100_000)}\n`;

      expect(() => {
        for (let i = 0; i < 12; i++) {
          parser.push(line);
        }
      }).toThrow(SseFrameTooLargeError);
    });

    it('throws for a single endless line, without waiting for its newline', () => {
      const parser = new SseParser();

      expect(() => parser.push('data: ' + 'x'.repeat(MAX_FRAME_CHARS + 1))).toThrow(
        SseFrameTooLargeError,
      );
    });

    it('accepts many frames that are each small, whatever the total', () => {
      const parser = new SseParser();
      let frames = 0;

      for (let i = 0; i < 20_000; i++) {
        frames += parser.push('event: token\ndata: {"text":"x"}\n\n').length;
      }

      expect(frames).toBe(20_000);
    });
  });
});
