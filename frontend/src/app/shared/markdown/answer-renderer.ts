import { Injectable, inject } from '@angular/core';
import { MarkdownService } from 'ngx-markdown';
import { hideCitationMarkers, sanitizeAnswerHtml } from './answer-html';

/**
 * An answer longer than this is shown as plain text: the answer budget is about 1,000 tokens (a few thousand characters), so nothing real comes
 * near it, and nested emphasis of this size already takes marked a noticeable time (it is re-parsed on every animation frame while streaming).
 */
export const MAX_RENDERED_CHARS = 8_000;
/** Deeper than this (nested quotes or lists, which a hostile document can ask for) is shown as plain text: deep DOM trees crash some renderers. */
export const MAX_NESTING = 32;
/** A run of this many quote markers cannot be an answer; it is a way to build a deep tree. */
const QUOTE_RUN = /(?:>\s*){24,}/;

/**
 * Markdown to a safe DocumentFragment. ngx-markdown (marked) turns the markdown into HTML and, with Angular's own sanitiser, takes a first
 * pass at it; `sanitizeAnswerHtml` (DOMPurify, a short allow-list) is the pass that decides what may reach the page.
 *
 * It never fails and never hands back something huge: input that is too long, too deeply nested, or that makes the parser throw (marked
 * overflows its stack on a few thousand `*` or `>`) is shown as **plain text**, which is inert. A blank bubble would look like a finished answer.
 * Provided by the chat shell together with `provideMarkdown()`, so the parser is only downloaded with the chat.
 */
@Injectable()
export class AnswerRenderer {
  private readonly markdown = inject(MarkdownService);

  /**
   * `citations` are the numbers of the sources the server sent for this answer: only those `[n]` markers are taken out of the text.
   * `unfinished` is for an answer that is still arriving or was stopped (no sources yet): every marker is hidden then.
   */
  async toFragment(
    markdown: string,
    citations: ReadonlySet<number>,
    unfinished = false,
  ): Promise<DocumentFragment> {
    // Shown as plain text (inert): the markers go from it too, or `[5]` would stay beside a list that is numbered 1, 2, 3.
    const plain = (): DocumentFragment => {
      const fragment = plainText(markdown);
      hideCitationMarkers(fragment, { sources: citations, unfinished });
      return fragment;
    };

    if (markdown.length > MAX_RENDERED_CHARS || QUOTE_RUN.test(markdown)) {
      return plain();
    }

    try {
      // decodeHtml is for text that came out of innerHTML; ours is plain markdown, and decoding entities would undo the escaping.
      // parse() answers with a promise of a string-or-promise: both are awaited.
      const parsed = await this.markdown.parse(markdown, { decodeHtml: false });
      const html = await parsed;
      const fragment = sanitizeAnswerHtml(html);
      if (depthOf(fragment) > MAX_NESTING) {
        return plain();
      }

      hideCitationMarkers(fragment, { sources: citations, unfinished });
      return fragment;
    } catch {
      return plain();
    }
  }
}

function plainText(text: string): DocumentFragment {
  const fragment = document.createDocumentFragment();
  const paragraph = document.createElement('p');
  paragraph.className = 'plain';
  paragraph.textContent = text;
  fragment.append(paragraph);
  return fragment;
}

/** The deepest nesting of elements in the fragment (iterative: a recursive walk would overflow on exactly the input it is looking for). */
function depthOf(fragment: DocumentFragment): number {
  let deepest = 0;
  const stack: { node: Element; depth: number }[] = Array.from(fragment.children, (node) => ({
    node,
    depth: 1,
  }));
  while (stack.length > 0) {
    const { node, depth } = stack.pop()!;
    deepest = Math.max(deepest, depth);
    for (const child of Array.from(node.children)) {
      stack.push({ node: child, depth: depth + 1 });
    }
  }

  return deepest;
}
