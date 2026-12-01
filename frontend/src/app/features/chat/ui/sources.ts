import type { AiCitation } from '../../../shared/api/models';

/** One file in the list under an answer, with every page of it the answer used. */
export interface SourceGroup {
  readonly documentId: string;
  readonly fileName: string;
  /** Each page once, smallest first. */
  readonly pages: readonly number[];
}

const MARKER = /\[(\d{1,3})\]/g;

/**
 * The short "Sources" list under an answer. The server sends one citation per chunk it used (`n` is the number the model wrote in the text,
 * so it can read 5, then 3). The reader should see neither those numbers nor one line per page, so this:
 *
 * - orders the sources by where the answer first uses them, and puts the ones the text never mentions (if any) after, by `n`;
 * - joins the pages of one file into one entry (`HR Policy Manual.pdf, pages 78, 82`).
 *
 * The list is numbered 1, 2, 3 by the screen. Pure and display only: it cannot add a source the server did not send, and the markers it
 * reads are only used to put the server's own list in order.
 */
export function groupSources(
  text: string,
  citations: readonly AiCitation[],
): readonly SourceGroup[] {
  if (citations.length === 0) {
    return [];
  }

  const byNumber = new Map<number, AiCitation>();
  for (const citation of citations) {
    if (!byNumber.has(citation.n)) {
      byNumber.set(citation.n, citation);
    }
  }

  const ordered: AiCitation[] = [];
  const seen = new Set<number>();
  for (const match of text.matchAll(MARKER)) {
    const n = Number(match[1]);
    const citation = byNumber.get(n);
    if (citation !== undefined && !seen.has(n)) {
      seen.add(n);
      ordered.push(citation);
    }
  }

  const unused = Array.from(byNumber.values())
    .filter((citation) => !seen.has(citation.n))
    .sort((a, b) => a.n - b.n);
  ordered.push(...unused);

  const groups = new Map<string, { fileName: string; pages: Set<number> }>();
  for (const citation of ordered) {
    const group = groups.get(citation.documentId);
    if (group === undefined) {
      groups.set(citation.documentId, {
        fileName: citation.fileName,
        pages: new Set([citation.page]),
      });
    } else {
      group.pages.add(citation.page);
    }
  }

  return Array.from(groups, ([documentId, group]) => ({
    documentId,
    fileName: group.fileName,
    pages: Array.from(group.pages).sort((a, b) => a - b),
  }));
}

/** `page 3` or `pages 78, 82`. */
export function pagesLabel(pages: readonly number[]): string {
  return `${pages.length === 1 ? 'page' : 'pages'} ${pages.join(', ')}`;
}
