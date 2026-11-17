import { Injectable, inject } from '@angular/core';
import { MarkdownService } from 'ngx-markdown';
import { applyCitations, sanitizeAnswerHtml } from './answer-html';

/**
 * Markdown to a safe DocumentFragment. ngx-markdown (marked) turns the markdown into HTML and, with Angular's own sanitiser, takes a first
 * pass at it; `sanitizeAnswerHtml` (DOMPurify, a short allow-list) is the pass that decides what may reach the page.
 */
@Injectable({ providedIn: 'root' })
export class AnswerRenderer {
  private readonly markdown = inject(MarkdownService);

  /** `citations` are the numbers of the sources the server sent for this answer; only those `[n]` become buttons. */
  async toFragment(markdown: string, citations: ReadonlySet<number>): Promise<DocumentFragment> {
    // decodeHtml is for text that came out of innerHTML; ours is plain markdown, and decoding entities would undo the escaping.
    const html = await await this.markdown.parse(markdown, { decodeHtml: false });
    const fragment = sanitizeAnswerHtml(html);
    applyCitations(fragment, citations);
    return fragment;
  }
}
