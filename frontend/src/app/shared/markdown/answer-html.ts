import DOMPurify from 'dompurify';

/**
 * Making the model's markdown safe to show (ADR-014, component 12, A9 and A10). The backend already strips images, HTML and external links
 * (ADR-011) but says plainly that e-mail links and bare domains can pass, and that the browser must sanitise: this is that.
 *
 * Nothing the model wrote is ever trusted to be markup. The order is: markdown to HTML, then DOMPurify with a short allow-list, then a pass of
 * our own over the links, then citation buttons made from the DOM. The result is a DocumentFragment that is appended as it is: it is never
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
/** A run of markers (`[3]`, `[3][5]`, `[3], [5]`) with the spaces before it, so removing it leaves no gap before a full stop. */
const MARKER_RUN = /[ \t]*\[\d{1,3}\](?:[ \t]*[,;]?[ \t]*\[\d{1,3}\])*/g;
/** The start of a marker that is still arriving (`[`, `[1`, `[12`) at the very end of a streaming answer. */
const PARTIAL_MARKER = /[ \t]*\[\d{0,3}$/;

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

/**
 * Takes the `[n]` citation markers out of the shown text. The reader sees the sources as a short list under the answer (numbered 1, 2, 3 in
 * the order they are first used), not as numbers inside every sentence. Done on the DOM, text node by text node, never by replacing text in
 * the markdown (ADR-011): an `[n]` inside a link, code or a code block is left alone, and nothing the model wrote is added to the page.
 * Hiding a marker is display only: the server has already checked every marker against the sources it retrieved.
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
  const texts: Text[] = [];
  for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) {
    const text = node as Text;
    if (text.parentElement?.closest('a, code, pre') == null) {
      texts.push(text);
    }
  }

  // The answer's last words, not a newline the markdown parser leaves after the last block: that is where a half-written marker is.
  let last: Text | undefined;
  for (let i = texts.length - 1; i >= 0 && last === undefined; i--) {
    if (texts[i].data.trim() !== '') {
      last = texts[i];
    }
  }

  for (const text of texts) {
    let cleaned = removeMarkers(text.data, hidden);
    if (visibility.unfinished && text === last) {
      cleaned = cleaned.replace(PARTIAL_MARKER, '');
    }

    if (cleaned === text.data) {
      continue;
    }

    if (cleaned === '') {
      text.remove();
    } else {
      text.data = cleaned;
    }
  }
}

function removeMarkers(data: string, hidden: (n: number) => boolean): string {
  return data.replace(MARKER_RUN, (run) => {
    const shown = Array.from(run.matchAll(MARKER), (match) => match[0]).filter(
      (marker) => !hidden(Number(marker.slice(1, -1))),
    );
    return shown.length === 0 ? '' : ` ${shown.join(' ')}`;
  });
}
