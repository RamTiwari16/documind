import DOMPurify from 'dompurify';

/**
 * Making the model's markdown safe to show (ADR-014, component 12, A9 and A10). The backend already strips images, HTML and external links
 * (ADR-011) but says plainly that e-mail links and bare domains can pass, and that the browser must sanitise: this is that.
 *
 * Nothing the model wrote is ever trusted to be markup. The order is: markdown to HTML, then DOMPurify with a short allow-list, then a pass of
 * our own over the links, then the `[n]` citation markers taken out of the shown text (ADR-023). The result is a DocumentFragment that is appended as it is: it is never
 * serialised to a string and parsed again, which is how mutation XSS gets in.
 */

const ALLOWED_TAGS = [
  'p',
  'br',
  'hr',
  'strong',
  'b',
  'em',
  'i',
  'del',
  'sup',
  'sub',
  'code',
  'pre',
  'blockquote',
  'ul',
  'ol',
  'li',
  'h1',
  'h2',
  'h3',
  'h4',
  'h5',
  'h6',
  'table',
  'thead',
  'tbody',
  'tr',
  'th',
  'td',
  'a',
];

/** Only `https://` and `http://`, after trimming (ADR-011). Not a scheme check through `new URL`, which lets `//host` and `\host` through. */
const SAFE_HREF = /^https?:\/\//i;

/** One DOMPurify instance of our own, so no other code's hooks or settings can change what it lets through. */
const purifier = DOMPurify(window);

export function sanitizeAnswerHtml(html: string): DocumentFragment {
  const fragment = purifier.sanitize(html, {
    ALLOWED_TAGS,
    // No `title`: a tooltip naming a different host than the link goes to would be a free spoof of the destination label.
    ALLOWED_ATTR: ['href'],
    ALLOW_DATA_ATTR: false,
    ALLOW_ARIA_ATTR: false,
    ALLOWED_URI_REGEXP: SAFE_HREF,
    ALLOW_UNKNOWN_PROTOCOLS: false,
    RETURN_DOM_FRAGMENT: true,
  });

  restrictLinks(fragment);
  return fragment;
}

/**
 * Our own rule on top of DOMPurify's (a second, simpler check that does not depend on how its URI test treats whitespace): a link keeps its
 * href only when the trimmed value starts with http:// or https://; it then opens in a new tab with `noopener noreferrer`. A link without
 * a safe href is not a link any more, but its text stays.
 */
function restrictLinks(fragment: DocumentFragment): void {
  for (const link of Array.from(fragment.querySelectorAll('a'))) {
    const href = link.getAttribute('href')?.trim() ?? '';

    if (SAFE_HREF.test(href)) {
      link.setAttribute('href', href);
      link.setAttribute('target', '_blank');
      link.setAttribute('rel', 'noopener noreferrer');
      showDestination(link, href);
    } else {
      link.replaceWith(...Array.from(link.childNodes));
    }
  }
}

/**
 * The answer's links are untrusted (a hostile document can tell the model to end with `www.evil.test/c?d=<the question>`; ADR-011 says bare
 * domains can pass the backend filter, and the system prompt forbids external links, so one is an anomaly). They stay usable, but the reader
 * is shown where a click goes, in text the model cannot style or hide: `link text (evil.test)`.
 */
function showDestination(link: HTMLAnchorElement, href: string): void {
  let host: string;
  try {
    host = new URL(href).hostname;
  } catch {
    // Not a URL a browser can use (`http://[123]/`). Fail closed, like everything else here: it is text, not a link.
    link.replaceWith(...Array.from(link.childNodes));
    return;
  }

  const label = document.createElement('span');
  label.className = 'host';
  label.textContent = ` (${host})`;
  link.after(label);
}

const MARKER = /\[(\d{1,3})\]/g;
/** What closes a phrase: a marker in front of one of these needs no space between it and the word before it. */
const CLOSING = /[.,;:!?)\]}%]/;

/** Which `[n]` markers the reader must not see. */
export interface MarkerVisibility {
  /**
   * The numbers of the sources the server sent for a finished answer. Only those markers are hidden (A10): a `[7]` the server did not
   * send stays as the plain text it is.
   */
  readonly sources: ReadonlySet<number>;
  /**
   * An answer that is still arriving (or was stopped) has no source list yet, so every well-formed marker is hidden, and so is the start
   * of one at the end of the text. Otherwise `[5]` would show for the whole answer and vanish at the end.
   */
  readonly unfinished: boolean;
}

/** The characters just outside a text node, in document order (`undefined` at the very start or end of the answer). */
interface Around {
  readonly before: string | undefined;
  readonly after: string | undefined;
}

/**
 * Takes the `[n]` citation markers out of the shown text. The reader sees the sources as a short list under the answer (numbered 1, 2, 3 in
 * the order they are first used), not as numbers inside every sentence. Done on the DOM, text node by text node, never by replacing text in
 * the markdown (ADR-011): an `[n]` inside a link, code or a code block is left alone, and nothing the model wrote is added to the page.
 *
 * The server checked the text WITH its markers in it (and its output filter and PII masker treat a marker as a separator), so taking a
 * marker out must not change what the words around it say (ADR-023):
 *
 * - where the marker sat between two words that would be joined (`ht[1]tp://x`), a single space is left in its place;
 * - a marker between two digits (`2345 [1] 6789`, `1[1]000`) is **not** hidden: removing it would turn two checked groups into one number
 *   the masker never saw.
 */
export function hideCitationMarkers(
  fragment: DocumentFragment,
  visibility: MarkerVisibility,
): void {
  if (!visibility.unfinished && visibility.sources.size === 0) {
    return;
  }

  const hidden = (n: number): boolean => visibility.unfinished || visibility.sources.has(n);
  const walker = document.createTreeWalker(fragment, NodeFilter.SHOW_TEXT);
  const all: Text[] = [];
  for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) {
    all.push(node as Text);
  }

  const editable = all.map((text) => text.parentElement?.closest('a, code, pre') == null);
  const blocks = all.map((text) => text.parentElement?.closest(BLOCKS) ?? null);

  // The answer's last words, not a newline the markdown parser leaves after the last block: that is where a half-written marker is.
  let last = -1;
  for (let i = all.length - 1; i >= 0 && last === -1; i--) {
    if (editable[i] && all[i].data.trim() !== '') {
      last = i;
    }
  }

  for (let i = 0; i < all.length; i++) {
    if (!editable[i]) {
      continue;
    }

    const text = all[i];
    const around: Around = {
      before: edgeChar(all, blocks, i, -1),
      after: edgeChar(all, blocks, i, 1),
    };
    let cleaned = removeMarkers(text.data, hidden, around);
    if (visibility.unfinished && i === last) {
      cleaned = dropPartialMarker(cleaned);
    }

    if (cleaned !== text.data) {
      // Emptied, not removed: the neighbours of the next node are read from this list.
      text.data = cleaned;
    }
  }
}

/** The nearest of these around a text is the "block" it belongs to: text in another block is not next to it (a list item and a table cell). */
const BLOCKS = 'p, li, td, th, h1, h2, h3, h4, h5, h6, blockquote, pre, tr';

/** The character next to node `i` on one side (`-1` before, `1` after), from the nearest node that has text, in the same block. */
function edgeChar(
  all: readonly Text[],
  blocks: readonly (Element | null)[],
  i: number,
  step: -1 | 1,
): string | undefined {
  for (let k = i + step; k >= 0 && k < all.length; k += step) {
    const data = all[k].data;
    if (data.length > 0) {
      if (blocks[k] !== blocks[i]) {
        return undefined;
      }

      return step < 0 ? data[data.length - 1] : data[0];
    }
  }

  return undefined;
}

const isBlank = (c: string | undefined): boolean => c === ' ' || c === '\t';
const isDigit = (c: string | undefined): boolean => c !== undefined && /\p{Nd}/u.test(c);

/** What may sit between two markers of one run: spaces, tabs and at most one comma or semicolon. */
function isRunGap(gap: string): boolean {
  let separators = 0;
  for (const c of gap) {
    if (c === ' ' || c === '\t') {
      continue;
    }

    if ((c === ',' || c === ';') && separators === 0) {
      separators++;
      continue;
    }

    return false;
  }

  return true;
}

/**
 * One pass over the text (linear: the runs are found from the markers, never by a pattern that scans whitespace). A run is `[3]`, `[3][5]`,
 * `[3], [5]` or `[3] [5]`; the spaces before it go with it.
 */
function removeMarkers(data: string, hidden: (n: number) => boolean, around: Around): string {
  const found = Array.from(data.matchAll(MARKER));
  if (found.length === 0) {
    return data;
  }

  let out = '';
  let copied = 0; // data[0 .. copied) is already in `out`
  let i = 0;
  while (i < found.length) {
    let j = i;
    while (
      j + 1 < found.length &&
      isRunGap(data.slice(found[j].index + found[j][0].length, found[j + 1].index))
    ) {
      j++;
    }

    const run = found.slice(i, j + 1);
    i = j + 1;
    const first = run[0].index;
    const end = run[run.length - 1].index + run[run.length - 1][0].length;
    const stays = run.filter((m) => !hidden(Number(m[1]))).map((m) => m[0]);
    if (stays.length === run.length) {
      continue; // nothing in this run is hidden: it is left as it is
    }

    let start = first;
    while (start > copied && isBlank(data[start - 1])) {
      start--;
    }

    const left = start > 0 ? data[start - 1] : around.before;
    let next = end;
    while (next < data.length && isBlank(data[next])) {
      next++;
    }

    const right = end < data.length ? data[end] : around.after;
    const afterSpaces = next < data.length ? data[next] : around.after;
    if (isDigit(left) && isDigit(afterSpaces)) {
      continue; // between two digits: hiding it would join two numbers the masker saw apart
    }

    let replacement = '';
    let resume = end;
    if (stays.length > 0) {
      replacement = `${start > 0 || around.before !== undefined ? ' ' : ''}${stays.join(' ')}`;
    } else if (left === undefined) {
      resume = next; // the start of the answer: no space is left in front of what follows
    } else if (
      !/\s/.test(left) &&
      right !== undefined &&
      !/\s/.test(right) &&
      !CLOSING.test(right)
    ) {
      replacement = ' '; // two words that the marker kept apart stay apart
    }

    out += data.slice(copied, start) + replacement;
    copied = resume;
  }

  return out + data.slice(copied);
}

/** Drops the start of a marker that is still arriving (`[`, `[1`, `[12`) at the very end of the text, with the spaces before it. */
function dropPartialMarker(data: string): string {
  const open = data.lastIndexOf('[');
  if (open === -1) {
    return data;
  }

  const tail = data.slice(open + 1);
  if (tail.length > 3 || !/^\d*$/.test(tail)) {
    return data;
  }

  let end = open;
  while (end > 0 && isBlank(data[end - 1])) {
    end--;
  }

  return data.slice(0, end);
}
