// Checks the PRODUCTION BUILD (run `npm run build` first; CI does). Acceptance criteria A6 (admin code is not in the initial download) and
// A17 (the page works with the nginx Content-Security-Policy: no inline script, no eval, no web fonts or other remote loads).
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const browser = path.join(__dirname, '..', 'dist', 'frontend', 'browser');

function read(name) {
  return fs.readFileSync(path.join(browser, name), 'utf8');
}

test('the production build exists (run `npm run build` first)', () => {
  assert.ok(fs.existsSync(path.join(browser, 'index.html')), `${browser}/index.html is missing`);
});

const index = fs.existsSync(path.join(browser, 'index.html')) ? read('index.html') : '';
const files = fs.existsSync(browser) ? fs.readdirSync(browser) : [];

test("A17: index.html has no inline script and no inline event handler (the CSP is script-src 'self')", () => {
  const scripts = [...index.matchAll(/<script\b([^>]*)>/gi)].map((m) => m[1]);
  assert.ok(scripts.length > 0);
  for (const attributes of scripts) {
    assert.match(attributes, /\bsrc="[^"]+"/, `an inline <script ${attributes}>`);
  }

  assert.doesNotMatch(index, /\son[a-z]+\s*=\s*["']/i);
});

test('A17: no JavaScript file uses eval or the Function constructor', () => {
  const offenders = files
    .filter((f) => f.endsWith('.js'))
    .filter((f) => /(^|[^\w.$])eval\s*\(|new\s+Function\s*\(/.test(read(f)));
  assert.deepEqual(offenders, []);
});

test('A17: the built page loads nothing from another origin and bundles no web font (the policy itself is pinned in security-rules.test.js)', () => {
  const remote = [index, ...files.filter((f) => f.endsWith('.css')).map(read)].flatMap((text) =>
    [
      ...text.matchAll(/(?:src|href)=["'](https?:)?\/\/[^"']+|url\(\s*["']?(https?:)?\/\/[^)]+/gi),
    ].map((m) => m[0]),
  );
  assert.deepEqual(remote, []);
  assert.deepEqual(
    files.filter((f) => /\.(woff2?|ttf|otf|eot)$/.test(f)),
    [],
    'a web font was bundled',
  );
});

test('A6: the admin pages are in a lazy chunk, not in anything the first page loads', () => {
  // What the browser downloads before any navigation: the entry script and everything it preloads.
  const initial = new Set(
    [...index.matchAll(/<(?:script|link)\b[^>]*(?:src|href)="([^"]+\.js)"/gi)].map((m) =>
      m[1].replace(/^\//, ''),
    ),
  );
  assert.ok(initial.size > 0);
  const marker = /Remove everybody/; // text that exists only in the admin permissions page

  const withMarker = files.filter((f) => f.endsWith('.js') && marker.test(read(f)));
  assert.ok(
    withMarker.length > 0,
    'the admin page text was not found in any chunk (the marker changed?)',
  );
  assert.deepEqual(
    withMarker.filter((f) => initial.has(f)),
    [],
    'admin code is in the initial download',
  );
});

test('A6: the markdown parser and the sanitiser are only downloaded with the chat, not by every visitor', () => {
  const initial = new Set(
    [...index.matchAll(/<(?:script|link)\b[^>]*(?:src|href)="([^"]+\.js)"/gi)].map((m) =>
      m[1].replace(/^\//, ''),
    ),
  );
  assert.ok(
    initial.size > 0,
    'no script of the first page was found in index.html (the regex broke?)',
  );
  const js = files.filter((f) => f.endsWith('.js'));
  // Text that only these libraries contain (a message of marked's own, and DOMPurify's option names).
  const markedFiles = js.filter((f) => read(f).includes('github.com/markedjs/marked'));
  const dompurifyFiles = js.filter(
    (f) => /ALLOWED_URI_REGEXP/.test(read(f)) && /FORBID_CONTENTS|SAFE_FOR_TEMPLATES/.test(read(f)),
  );
  assert.ok(markedFiles.length > 0, 'marked was not found in the build (the marker changed?)');
  assert.ok(
    dompurifyFiles.length > 0,
    'DOMPurify was not found in the build (the marker changed?)',
  );
  assert.deepEqual(
    markedFiles.filter((f) => initial.has(f)),
    [],
    'marked is in the initial download',
  );
  assert.deepEqual(
    dompurifyFiles.filter((f) => initial.has(f)),
    [],
    'DOMPurify is in the initial download',
  );
});

test('A6: the WebGL orb (the ogl library and its shader) is a lazy chunk of its own, downloaded when an orb is first shown and by nobody before', () => {
  const initial = new Set(
    [...index.matchAll(/<(?:script|link)\b[^>]*(?:src|href)="([^"]+\.js)"/gi)].map((m) =>
      m[1].replace(/^\//, ''),
    ),
  );
  assert.ok(
    initial.size > 0,
    'no script of the first page was found in index.html (the regex broke?)',
  );
  const js = files.filter((f) => f.endsWith('.js'));
  // ogl's own error message, and a name only the orb's shader contains.
  const oglFiles = js.filter((f) => read(f).includes('unable to create webgl context'));
  const shaderFiles = js.filter((f) => /snoise3/.test(read(f)));
  assert.ok(oglFiles.length > 0, 'ogl was not found in the build (the marker changed?)');
  assert.ok(
    shaderFiles.length > 0,
    "the orb's shader was not found in the build (the marker changed?)",
  );
  assert.deepEqual(
    oglFiles.filter((f) => initial.has(f)),
    [],
    'ogl is in the initial download',
  );
  assert.deepEqual(
    shaderFiles.filter((f) => initial.has(f)),
    [],
    "the orb's shader is in the initial download",
  );
});

test("ADR-016: no built chunk (the app's, ogl's, Angular's) can ask for the microphone, camera or location", () => {
  const asking = files
    .filter((f) => f.endsWith('.js'))
    .filter((f) =>
      /getusermedia|getDisplayMedia|\.mediaDevices|\.geolocation|new\s+(?:window\.)?(?:webkit)?AudioContext\b|MediaRecorder/i.test(
        read(f),
      ),
    );
  assert.deepEqual(asking, []);
});
