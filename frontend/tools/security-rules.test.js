// Source-level security rules for the browser app (ADR-013, ADR-014, acceptance criteria A1, A9, A15, A17).
// ESLint covers folder boundaries; these rules are about WHAT the code is allowed to contain at all, and a plain scan is the most honest
// way to say "nowhere": a new file cannot slip past a rule it does not know about.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const src = path.join(__dirname, '..', 'src');

function* walk(dir) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      yield* walk(full);
    } else if (/\.(ts|html)$/.test(entry.name)) {
      yield full;
    }
  }
}

const rel = (file) => path.relative(src, file).split(path.sep).join('/');
const isSpec = (file) => file.endsWith('.spec.ts');
const isGenerated = (file) =>
  file.startsWith('app/core/api/generated/') || file.startsWith('app/shared/api/models/');

/** Production files with comments removed, so a rule is not tripped by a sentence that explains it. */
const production = [...walk(src)]
  .map((file) => ({ file: rel(file), text: fs.readFileSync(file, 'utf8') }))
  .filter(({ file }) => !file.endsWith('.spec.ts'))
  .map(({ file, text }) => ({
    file,
    text,
    code: text
      .replace(/\/\*[\s\S]*?\*\//g, '')
      .replace(/(^|[^:])\/\/.*$/gm, '$1')
      .replace(/<!--[\s\S]*?-->/g, ''),
  }));

function filesMatching(pattern, { except = () => false, raw = false } = {}) {
  return production
    .filter((entry) => !except(entry.file) && pattern.test(raw ? entry.text : entry.code))
    .map(({ file }) => file);
}

test('there are production files to scan (the scan itself works)', () => {
  assert.ok(production.length > 50, `only ${production.length} files found`);
  assert.ok(production.some(({ file }) => file === 'app/core/auth/token-store.ts'));
});

test('A9: nothing writes HTML into the page: no innerHTML, outerHTML, insertAdjacentHTML, document.write, setHTMLUnsafe, parseHTMLUnsafe, srcdoc or [innerHTML]', () => {
  assert.deepEqual(
    filesMatching(
      /\b(innerHTML|outerHTML|insertAdjacentHTML|document\.write(ln)?|setHTMLUnsafe|parseHTMLUnsafe|srcdoc)\b/,
    ),
    [],
  );
});

test("A9: nothing opts out of Angular's sanitiser (bypassSecurityTrust*)", () => {
  assert.deepEqual(filesMatching(/bypassSecurityTrust/), []);
});

test('A9: the only code that builds DOM from model text is shared/markdown, and it goes through DOMPurify', () => {
  assert.deepEqual(filesMatching(/\bDOMPurify\b/), ['app/shared/markdown/answer-html.ts']);
  assert.deepEqual(filesMatching(/\breplaceChildren\b/), [
    'app/shared/markdown/markdown-view.component.ts',
  ]);
});

test('A1: the access token is never put in localStorage, sessionStorage, IndexedDB or a cookie', () => {
  // One file is allowed to touch the storage, and only to remember which palette the person chose (ADR-016). The list is pinned: a second file
  // that wants the storage has to be added here on purpose, with a reason.
  assert.deepEqual(filesMatching(/\b(localStorage|sessionStorage|indexedDB|document\.cookie)\b/), [
    'app/core/theme/theme.ts',
  ]);
});

test('A1: the one file that uses localStorage knows nothing about sessions, tokens or the user, and stores one key holding a palette name', () => {
  const theme = production.find(({ file }) => file === 'app/core/theme/theme.ts');
  assert.ok(theme);
  assert.doesNotMatch(theme.code, /\b(token|auth|session|user|jwt|password|email)\b/i);
  assert.deepEqual(theme.code.match(/\blocalStorage\.(\w+)\(/g).sort(), [
    'localStorage.getItem(',
    'localStorage.setItem(',
  ]);
  assert.equal(
    (theme.code.match(/setItem\(/g) ?? []).length,
    1,
    'only the palette name is written',
  );
});

test('A17: no eval, no Function constructor, no string timers', () => {
  assert.deepEqual(
    filesMatching(
      /\beval\s*\(|\bnew\s+Function\s*\(|\bsetTimeout\s*\(\s*['"`]|\bsetInterval\s*\(\s*['"`]/,
    ),
    [],
  );
});

test('A17: no inline script or event-handler attributes in templates', () => {
  assert.deepEqual(filesMatching(/<script\b/), []);
  assert.deepEqual(filesMatching(/\son(click|load|error|mouseover|focus)\s*=\s*["']/i), []);
});

test('A15: fetch is called in exactly one place, the chat stream client', () => {
  assert.deepEqual(filesMatching(/\bfetch\s*\(|globalThis\.fetch|window\.fetch/), [
    'app/features/chat/data-access/chat-stream.service.ts',
  ]);
  assert.deepEqual(filesMatching(/\bXMLHttpRequest\b/), []);
  assert.deepEqual(filesMatching(/\bnavigator\.sendBeacon\b/), []);
});

test('A15: HttpClient is used only in core/ and in data-access/ (and by the generated client, which lives in core/api)', () => {
  const offenders = filesMatching(/from\s+['"]@angular\/common\/http['"]/, {
    except: (file) =>
      file.startsWith('app/core/') ||
      /^app\/features\/[^/]+\/data-access\//.test(file) ||
      file === 'app/app.config.ts',
  });
  assert.deepEqual(offenders, []);
});

test('A15: the generated API client is in core/api and its types are in shared/api, nowhere else', () => {
  const generated = production
    .map(({ file }) => file)
    .filter((file) => /\/generated\//.test(file) || file.includes('/api/models/'));
  for (const file of generated) {
    assert.ok(
      isGenerated(file),
      `${file} looks generated but is outside core/api/generated and shared/api/models`,
    );
  }

  const services = filesMatching(/Generated by orval/, { raw: true }).filter((file) =>
    file.endsWith('.service.ts'),
  );
  assert.ok(
    services.length > 0 && services.every((file) => file.startsWith('app/core/api/generated/')),
    services.join(', '),
  );
  const models = filesMatching(/Generated by orval/, { raw: true }).filter(
    (file) => !file.endsWith('.service.ts') && !file.endsWith('index.ts'),
  );
  assert.ok(
    models.every((file) => file.startsWith('app/shared/api/models/')),
    models.join(', '),
  );
});

test('A16: nothing logs: no console calls in production code (a failed start-up is reported by main.ts, nothing else)', () => {
  assert.deepEqual(
    filesMatching(/\bconsole\.(log|info|debug|warn|error|trace|dir)\b/, {
      except: (file) => file === 'main.ts',
    }),
    [],
  );
});

test('ADR-013: the bearer header is built in exactly two places, the HTTP interceptor and the chat stream client', () => {
  assert.deepEqual(filesMatching(/Bearer\s*\$\{/).sort(), [
    'app/core/http/auth.interceptor.ts',
    'app/features/chat/data-access/chat-stream.service.ts',
  ]);
});

test('ADR-013: the token store is read only by the interceptor, the stream client and the session service', () => {
  const readers = filesMatching(/\btokens?\.token\(\)|TokenStore/, {
    except: (file) => file === 'app/core/auth/token-store.ts',
  }).sort();
  assert.deepEqual(readers, [
    'app/core/auth/auth-session.ts',
    'app/core/http/auth.interceptor.ts',
    'app/features/chat/data-access/chat-stream.service.ts',
  ]);
});

const nginxConf = fs.readFileSync(path.join(__dirname, '..', 'nginx.conf'), 'utf8');

/**
 * nginx.conf as nginx reads it, in the part that matters here: comments removed, then split into statements (ended by `;`) and blocks (opened
 * by `{`, closed by `}`), with quoted text kept whole. Each statement knows the blocks it is inside, so a header set in a `location` is
 * found wherever it sits on the line. A `{` inside an unquoted word is reported: nginx ends the word there (a regex containing `}` or `;`
 * must be quoted, as its documentation says), so that line would not load.
 */
function parseNginx(text) {
  const statements = [];
  const problems = [];
  const stack = [];
  let current = '';
  let quote = null;
  for (const ch of text.replace(/#.*$/gm, '')) {
    if (quote !== null) {
      current += ch;
      if (ch === quote) {
        quote = null;
      }
    } else if (ch === '"' || ch === "'") {
      quote = ch;
      current += ch;
    } else if (ch === ';') {
      statements.push({ blocks: [...stack], text: current.replace(/\s+/g, ' ').trim() });
      current = '';
    } else if (ch === '{') {
      if (current.length > 0 && !/\s$/.test(current)) {
        problems.push(`an unquoted "{" inside a word: ${current.trim().slice(-50)}{`);
      }

      stack.push(current.replace(/\s+/g, ' ').trim());
      current = '';
    } else if (ch === '}') {
      stack.pop();
      current = '';
    } else {
      current += ch;
    }
  }

  return { statements, problems, balanced: stack.length === 0 && quote === null };
}

const nginx = parseNginx(nginxConf);

test('nginx.conf: it is read as intended (quotes closed, blocks balanced, no unquoted brace inside a regex)', () => {
  assert.deepEqual(nginx.problems, []);
  assert.ok(nginx.balanced, 'unbalanced braces or quotes');
  assert.ok(
    nginx.statements.some(
      (s) =>
        s.text.startsWith('proxy_pass') &&
        s.blocks.some((b) => b.startsWith('location ~ "^/api/folders/')),
    ),
    'the upload location (with its quoted regex) was not found',
  );
});

test('A17: the nginx Content-Security-Policy is exactly this (any other directive or source is a deliberate change to this test)', () => {
  const header = /add_header Content-Security-Policy "([^"]+)"/.exec(nginxConf);
  assert.ok(header, 'nginx.conf has no Content-Security-Policy header');
  const policy = Object.fromEntries(
    header[1]
      .split(';')
      .map((directive) => directive.trim())
      .filter(Boolean)
      .map((directive) => {
        const [name, ...values] = directive.split(/\s+/);
        return [name, values];
      }),
  );

  // style 'unsafe-inline': Angular component styles. img data: the Material components' inline icons. Nothing else leaves 'self'.
  assert.deepEqual(policy, {
    'default-src': ["'self'"],
    'script-src': ["'self'"],
    'style-src': ["'self'", "'unsafe-inline'"],
    'img-src': ["'self'", 'data:'],
    'font-src': ["'self'"],
    'connect-src': ["'self'"],
    'base-uri': ["'self'"],
    'object-src': ["'none'"],
    'form-action': ["'self'"],
    'frame-ancestors': ["'none'"],
  });
});

test('A17: the two other security headers have exactly these values', () => {
  const headers = nginx.statements
    .filter((s) => s.text.startsWith('add_header'))
    .map((s) => s.text);
  assert.ok(headers.includes('add_header X-Content-Type-Options "nosniff" always'));
  assert.ok(headers.includes('add_header Referrer-Policy "no-referrer" always'));
});

test('A17: every security header is set for the whole server and with `always` (an add_header inside a location silently drops them for it)', () => {
  const headers = nginx.statements.filter((s) => s.text.startsWith('add_header'));

  assert.deepEqual(
    headers.filter((h) => h.blocks.some((b) => b.startsWith('location'))).map((h) => h.text),
    [],
    'an add_header inside a location block replaces every header set at server level for that location',
  );
  assert.deepEqual(headers.map((h) => h.text.split(' ')[1]).sort(), [
    'Content-Security-Policy',
    'Referrer-Policy',
    'X-Content-Type-Options',
  ]);
  for (const { text } of headers) {
    assert.match(text, / always$/, `${text} would not be sent with an error response`);
  }
});

test('nginx: the upload limits do not count the status poll (a bodyless GET) and count everything else, so changing the method is no way round them', () => {
  const map = nginx.statements.filter((s) => s.blocks.some((b) => b.startsWith('map ')));
  const header = nginxConf.match(/^map\s+("[^"]+")\s+\$upload_limit_key\s*\{/m);
  assert.ok(header, 'the upload limit key must come from a map named $upload_limit_key');
  assert.equal(header[1], '"$request_method:$content_length$http_transfer_encoding"');
  assert.ok(
    map.some((s) => s.text === 'default $binary_remote_addr'),
    'the default key is the client address',
  );

  // The one exemption, evaluated as nginx would (the first matching regex wins; the source string is method:length+transfer-encoding).
  const exempt = map.find((s) => /^"~.*" ""$/.test(s.text));
  assert.ok(exempt, 'no regex entry with an empty result');
  const pattern = new RegExp(/^"~(.*)" ""$/.exec(exempt.text)[1]);
  const counted = (method, contentLength = '', transferEncoding = '') =>
    !pattern.test(`${method}:${contentLength}${transferEncoding}`);

  assert.equal(counted('GET'), false, 'the status poll');
  assert.equal(counted('HEAD'), false);
  assert.equal(counted('POST', '20971520'), true, 'an upload');
  assert.equal(counted('POST'), true);
  for (const method of ['PUT', 'PATCH', 'DELETE', 'OPTIONS', 'PROPFIND', 'get']) {
    assert.equal(counted(method, '22000000'), true, `${method} with a body`);
    assert.equal(counted(method), true, `${method} without one (never exempt)`);
  }

  assert.equal(counted('GET', '22000000'), true, 'a GET that declares a body');
  assert.equal(counted('GET', '', 'chunked'), true, 'a GET with a chunked body');
  assert.equal(
    counted('GET', '0'),
    true,
    'an explicit length is counted too (browsers do not send one on a GET)',
  );

  const zones = nginx.statements.filter((s) => /^limit_(conn|req)_zone /.test(s.text));
  assert.equal(zones.length, 2);
  for (const { text } of zones) {
    assert.match(
      text,
      /^limit_(conn|req)_zone \$upload_limit_key /,
      `${text} is not keyed on the map`,
    );
  }
});

test('ADR-016: the app never asks for a device: no microphone, camera, location, notifications or audio capture (the orb is decorative; the component it was adapted from listened to the microphone)', () => {
  assert.deepEqual(
    filesMatching(
      /\b(getUserMedia|webkitGetUserMedia|mozGetUserMedia|getDisplayMedia|mediaDevices|geolocation|AudioContext|webkitAudioContext|MediaRecorder|Notification\.requestPermission|navigator\.permissions|navigator\.bluetooth|navigator\.usb)\b/,
    ),
    [],
  );
});
