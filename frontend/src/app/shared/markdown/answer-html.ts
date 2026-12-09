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

  const checked = requireFragment(fragment);
  restrictLinks(checked);
  return checked;
}

/**
 * DOMPurify returns null when it cannot parse the input (typed since 3.5; we parse as HTML, so it should not happen), and the input string
 * itself in an environment it does not support. Neither may be shown: this throws, and `AnswerRenderer` shows the answer as plain text
 * (inert) instead, never a blank bubble. It checks the type only, it makes nothing safe. Exported for its test.
 */
export function requireFragment(value: unknown): DocumentFragment {
  if (!(value instanceof DocumentFragment)) {
    throw new TypeError('The sanitiser did not return a document fragment.');
  }

  return value;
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
/**
 * What closes a phrase: a marker in front of one of these needs no space between it and the word before it. Not `]`: taking `[2]` out of
 * `[9[2]]` would leave `[9]`, a marker the server had already taken out, written by the model. Tested on the NFKC form of one character
 * (a full-width comma is a comma, an ellipsis is three full stops).
 */
const CLOSING = /^[.,;:!?)}%\u0964\u0965\u00bb\u2019\u201d\u3001\u3002\u300d\u300f\u3011]+$/u;
const isClosing = (char: string): boolean => CLOSING.test(char.normalize('NFKC'));
/**
 * What can sit between two groups of digits of one number as the PII detector reads it: white space of any kind, invisible characters, dashes,
 * a full stop, brackets (`]` too), a plus, a slash, the minus sign, the swung dash, the tilde operator and the prolonged sound mark. Tested on
 * the NFKC form of one character, as the detector folds look-alikes (a no-break space, a full-width bracket) before it reads the text. The
 * list is checked against the detector itself (`pii-separators.json`, see ADR-023). A colon between digits is read too, but a marker taken
 * out from beside one leaves a space, which the detector does not read across, so it is not a separator here.
 */
const GAP = /^[\s\u0085\p{Pd}\p{Cf}.()\]+/\u2212\u2053\u223c\u30fc]$/u;
/** A decimal digit of any script, also the "mathematical" ones outside the first 65,536 code points (tested on the NFKC form, like the detector). */
const DIGIT = /^\p{Nd}+$/u;
/**
 * The most separator characters on both sides of a marker together for two groups of digits to still count as one number. A number written
 * with separators needs two or three (`(020) 1234-5678`); six is well beyond that, and a longer gap is no number.
 */
const MAX_GAP = 6;
/** The most characters one look around a marker walks over (a marker costs a step per character), so a hostile run of markers cannot make the pass slow. */
const SCAN_LIMIT = 256;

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

/** The nearest of these around a text is the "block" it belongs to: text in another block is not next to it (a list item and a table cell). */
const BLOCKS = 'p, li, td, th, h1, h2, h3, h4, h5, h6, blockquote, pre, tr';

/**
 * Takes the `[n]` citation markers out of the shown text. The reader sees the sources as a short list under the answer (numbered 1, 2, 3 in
 * the order they are first used), not as numbers inside every sentence. Done on the DOM, text node by text node, never by replacing text in
 * the markdown (ADR-011): an `[n]` inside a link, code or a code block is left alone, and nothing the model wrote is added to the page.
 *
 * The server checked the text WITH its markers in it (its output filter and PII masker read a marker as a separator), so taking a marker
 * out must not change what the words around it say (ADR-023). Two rules, both read from the **whole block** of the answer (across inline
 * elements such as bold text, whatever the markup around the marker), never from one text node:
 *
 * - **Digits.** A marker whose nearest letter or digit on each side is a digit (a decimal digit of any script, folded like the detector
 *   folds it), with only separators between them (white space of any kind, dashes, `.`, brackets, `+`, `/`, other markers), is **not
 *   hidden**: removing it would turn two groups of digits the masker saw apart into one number it never saw (`2345 [1] 6789`, `3[1].5`,
 *   `98765[1]- 43210`).
 * - **Words.** Where the marker sat between two words that would be joined (`ht[1]tp://x`, `user@example[1].com`), a single space is left in
 *   its place. No space is left only before the end of a phrase: white space, the end of the block, or punctuation that is itself followed by
 *   one of those (`word [1].` becomes `word.`, `www[1].evil.test` does not become a host). A space or tab in another text node does not count
 *   as that white space: its own marker may take it out (`X [1]<em>[3]</em> [2]Y`), so a space is left.
 *
 * This is a bounded heuristic, not a proof: it cannot know every pattern the masker or a reader would read as one value. When a look
 * around a marker gives up (a hostile run of markers longer than `SCAN_LIMIT`), the marker stays visible.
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
  const found = all.map((text) => Array.from(text.data.matchAll(MARKER)));
  const flat = flatten(all, blocks, found);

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

    // `flat` holds the text as it was before this pass, so what one node decides never depends on what an earlier node already changed.
    let cleaned =
      found[i].length === 0 ? all[i].data : removeMarkers(flat, i, all[i].data, found[i], hidden);
    if (visibility.unfinished && i === last) {
      cleaned = dropPartialMarker(cleaned);
    }

    if (cleaned !== all[i].data) {
      // Emptied, not removed: the neighbours of the next node are read from `flat`.
      all[i].data = cleaned;
    }
  }
}

/** The text of the whole answer as it was, in one string, so a look at what is next to a marker does not stop at the edge of a text node. */
interface Flat {
  /** Every text node's text, one after the other. */
  readonly text: string;
  /** 1 where a character belongs to a `[n]` marker (hidden or not, in code or not): a look around a marker steps over those. */
  readonly marker: Uint8Array;
  /** Where text node `k` starts in `text`. */
  readonly offset: readonly number[];
  /** The block of text node `k` is `text[lo[k] .. hi[k])`: text in another block is not next to it. */
  readonly lo: readonly number[];
  readonly hi: readonly number[];
}

function flatten(
  all: readonly Text[],
  blocks: readonly (Element | null)[],
  found: readonly (readonly RegExpExecArray[])[],
): Flat {
  const offset: number[] = [];
  let text = '';
  for (const node of all) {
    offset.push(text.length);
    text += node.data;
  }

  const marker = new Uint8Array(text.length);
  found.forEach((matches, k) => {
    for (const m of matches) {
      marker.fill(1, offset[k] + m.index, offset[k] + m.index + m[0].length);
    }
  });

  const lo: number[] = [];
  const hi: number[] = [];
  for (let k = 0; k < all.length; k++) {
    lo.push(k > 0 && blocks[k] === blocks[k - 1] ? lo[k - 1] : offset[k]);
  }

  for (let k = all.length - 1; k >= 0; k--) {
    hi[k] =
      k < all.length - 1 && blocks[k] === blocks[k + 1]
        ? hi[k + 1]
        : offset[k] + all[k].data.length;
  }

  return { text, marker, offset, lo, hi };
}

/** What a look next to a marker found: a character, the edge of the block, or nothing it could decide before it gave up. */
interface Probe {
  readonly char: string | undefined;
  readonly outcome: 'found' | 'edge' | 'far';
  /** How many separator characters the look walked over (only when it was asked to skip them). */
  readonly gap: number;
  /** Where the character starts in `Flat.text` (-1 when the look found none). */
  readonly index: number;
}

/** The code point that ends just before `end`. */
function codePointBefore(text: string, end: number): string {
  const low = text.charCodeAt(end - 1);
  if (low >= 0xdc00 && low <= 0xdfff && end >= 2) {
    const high = text.charCodeAt(end - 2);
    if (high >= 0xd800 && high <= 0xdbff) {
      return text.slice(end - 2, end);
    }
  }

  return text.charAt(end - 1);
}

/**
 * The nearest character that is not part of a marker, from `at` on in direction `step`, inside `[lo, hi)`. With `skipGap` the separators
 * a number can be written with (GAP) are stepped over too and counted. A character is a whole code point (an astral digit is one).
 */
function probe(
  flat: Flat,
  at: number,
  step: -1 | 1,
  lo: number,
  hi: number,
  skipGap: boolean,
): Probe {
  let gap = 0;
  let i = at;
  for (let steps = 0; steps < SCAN_LIMIT; steps++) {
    if (i < lo || i >= hi) {
      return { char: undefined, outcome: 'edge', gap, index: -1 };
    }

    if (flat.marker[i] === 1) {
      i += step;
      continue;
    }

    const char =
      step < 0
        ? codePointBefore(flat.text, i + 1)
        : String.fromCodePoint(flat.text.codePointAt(i)!);
    const index = step < 0 ? i + 1 - char.length : i;
    i += step * char.length;
    if (skipGap && GAP.test(char.normalize('NFKC'))) {
      gap++;
      if (gap > MAX_GAP) {
        return { char, outcome: 'found', gap, index }; // no number has a gap this long; stops the walk early (a bound on work)
      }

      continue;
    }

    return { char, outcome: 'found', gap, index };
  }

  return { char: undefined, outcome: 'far', gap, index: -1 };
}

/**
 * Whether the character at `index` will still separate what is on either side of the marker when the pass is done. A space or a tab in
 * ANOTHER text node may be one that node's own marker takes out with it (the blanks before a hidden marker go with it, and two markers each
 * relying on the blank beside the other would leave nothing: `X [1]<em>[3]</em> [2]Y`), so it does not count. A blank in the node being
 * edited is not taken by any other marker of it. Other white space (a no-break space, a line break) is never taken out.
 */
const survives = (char: string, index: number, own: Own): boolean =>
  /\s/.test(char) && (!isBlank(char) || (index >= own.from && index < own.to));

/** The part of `Flat.text` that is the text node being edited. */
interface Own {
  readonly from: number;
  readonly to: number;
}

const isSpace = (probed: Probe, own: Own): boolean =>
  probed.char !== undefined && survives(probed.char, probed.index, own);
/** A digit, or a look that gave up (it must not be trusted to be something else). */
const isDigitLike = (probed: Probe): boolean =>
  probed.outcome === 'far' ||
  (probed.char !== undefined && DIGIT.test(probed.char.normalize('NFKC')));

/**
 * True when what follows `from` is the end of a phrase: closing punctuation (any number of marks, markers stepped over), and then white space or
 * the end of the block. `www[1].evil.test` is not one (a letter follows the full stop), `word [1].` and `word [1]).` are.
 */
function endsPhrase(flat: Flat, from: number, hi: number, own: Own): boolean {
  let i = from;
  for (let steps = 0; steps < SCAN_LIMIT; steps++) {
    if (i >= hi) {
      return true;
    }

    if (flat.marker[i] === 1) {
      i++;
      continue;
    }

    const char = String.fromCodePoint(flat.text.codePointAt(i)!);
    if (/\s/.test(char)) {
      return survives(char, i, own); // a blank another node may take out is no end
    }

    if (!isClosing(char)) {
      return false;
    }

    i += char.length;
  }

  return false;
}

const isBlank = (c: string | undefined): boolean => c === ' ' || c === '\t';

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
 * One pass over the text of node `k` (linear: the runs are found from the markers, never by a pattern that scans whitespace). A run is `[3]`,
 * `[3][5]`, `[3], [5]` or `[3] [5]`; the spaces before it go with it. What is next to a run is read from `flat` (see `hideCitationMarkers`).
 */
function removeMarkers(
  flat: Flat,
  k: number,
  data: string,
  found: readonly RegExpExecArray[],
  hidden: (n: number) => boolean,
): string {
  const base = flat.offset[k];
  const lo = flat.lo[k];
  const hi = flat.hi[k];
  const own: Own = { from: base, to: base + data.length };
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

    // Digits on both sides, with only separators between: hiding the run would join two numbers the masker saw apart.
    const before = probe(flat, base + first - 1, -1, lo, hi, true);
    if (isDigitLike(before)) {
      const after = probe(flat, base + end, 1, lo, hi, true);
      if (isDigitLike(after) && before.gap + after.gap <= MAX_GAP) {
        continue;
      }
    }

    let start = first;
    while (start > copied && isBlank(data[start - 1])) {
      start--;
    }

    let next = end;
    while (next < data.length && isBlank(data[next])) {
      next++;
    }

    const left = probe(flat, base + start - 1, -1, lo, hi, false);
    const right = probe(flat, base + end, 1, lo, hi, false);
    let replacement = '';
    let resume = end;
    if (stays.length > 0) {
      replacement = `${left.outcome === 'edge' ? '' : ' '}${stays.join(' ')}`;
    } else if (left.outcome === 'edge') {
      resume = next; // the start of the block: no space is left in front of what follows
    } else if (
      !isSpace(left, own) &&
      right.outcome !== 'edge' &&
      !isSpace(right, own) &&
      !(isClosing(right.char ?? '') && endsPhrase(flat, base + end, hi, own))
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
