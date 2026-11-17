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

/**
 * Turns `[n]` into a citation button, **only** where `n` is a source the server really sent (A10). Done on the DOM, text node by text node,
 * never by replacing text in the markdown (ADR-011): an `[n]` inside a link, code or a code block is left alone, an unknown `[n]` stays
 * plain text, and the button holds nothing the model wrote except the number it was matched on.
 */
export function applyCitations(fragment: DocumentFragment, available: ReadonlySet<number>): void {
  if (available.size === 0) {
    return;
  }

  const walker = document.createTreeWalker(fragment, NodeFilter.SHOW_TEXT);
  const texts: Text[] = [];
  for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) {
    texts.push(node as Text);
  }

  for (const text of texts) {
    if (text.parentElement?.closest('a, code, pre') != null) {
      continue;
    }

    const replacement = split(text.data, available);
    if (replacement !== null) {
      text.replaceWith(...replacement);
    }
  }
}

function split(data: string, available: ReadonlySet<number>): Node[] | null {
  const parts: Node[] = [];
  let last = 0;

  for (const match of data.matchAll(MARKER)) {
    const n = Number(match[1]);
    if (!available.has(n)) {
      continue;
    }

    if (match.index > last) {
      parts.push(document.createTextNode(data.slice(last, match.index)));
    }

    parts.push(citationButton(n));
    last = match.index + match[0].length;
  }

  if (parts.length === 0) {
    return null;
  }

  if (last < data.length) {
    parts.push(document.createTextNode(data.slice(last)));
  }

  return parts;
}

function citationButton(n: number): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'cite';
  button.dataset['n'] = String(n);
  button.setAttribute('aria-label', `Source ${n}`);
  button.textContent = `[${n}]`;
  return button;
}
