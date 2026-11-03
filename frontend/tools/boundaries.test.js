// Architecture test for the frontend folder boundaries (spec 4.4 / acceptance criterion A7).
// Lints deliberately good and bad files under tools/boundary-fixtures with the real rules.
const { test, before } = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const { ESLint } = require('eslint');
const tseslint = require('typescript-eslint');
const { boundariesConfig } = require('../eslint.boundaries.js');

const root = path.join(__dirname, 'boundary-fixtures');
let messagesByFile;

before(async () => {
  const eslint = new ESLint({
    cwd: root,
    overrideConfigFile: true,
    overrideConfig: [
      { files: ['**/*.ts'], languageOptions: { parser: tseslint.parser } },
      ...boundariesConfig(root),
    ],
  });
  const results = await eslint.lintFiles(['src/**/*.ts']);
  messagesByFile = new Map(
    results.map((r) => [path.relative(root, r.filePath).split(path.sep).join('/'), r.messages]),
  );
});

function rulesReportedFor(file) {
  assert.ok(messagesByFile.has(file), `fixture ${file} was not linted`);
  return messagesByFile.get(file).map((m) => m.ruleId);
}

const allowed = [
  'src/main.ts',
  'src/app/app.ts',
  'src/app/core/ok-core.ts',
  'src/app/shared/util.ts',
  'src/app/features/demo/ui/ok-ui.ts',
  'src/app/features/demo/data-access/demo.store.ts',
  'src/app/features/demo/pages/demo.page.ts',
];

for (const file of allowed) {
  test(`allowed: ${file} has no violations`, () => {
    assert.deepEqual(rulesReportedFor(file), []);
  });
}

const forbidden = [
  ['src/app/core/bad-core.ts', 'boundaries/dependencies', 'core must not import features'],
  [
    'src/app/core/bad-core-app-shell.ts',
    'boundaries/dependencies',
    'core must not import the app shell',
  ],
  [
    'src/app/features/demo/ui/bad-ui-data-access.ts',
    'boundaries/dependencies',
    'ui must not import data-access',
  ],
  ['src/app/features/demo/ui/bad-ui-core.ts', 'boundaries/dependencies', 'ui must not import core'],
  [
    'src/app/features/demo/ui/bad-ui-http.ts',
    'no-restricted-imports',
    'ui must not use HttpClient',
  ],
  ['src/app/features/demo/ui/bad-ui-fetch.ts', 'no-restricted-syntax', 'ui must not call fetch()'],
  [
    'src/app/features/demo/ui/bad-ui-dynamic-http.ts',
    'no-restricted-syntax',
    'ui must not dynamically import HttpClient',
  ],
  [
    'src/app/features/demo/ui/bad-ui-xhr.ts',
    'no-restricted-syntax',
    'ui must not use XMLHttpRequest',
  ],
  [
    'src/app/shared/bad-shared-fetch.ts',
    'no-restricted-syntax',
    'shared must not call window.fetch()',
  ],
  [
    'src/app/features/demo/data-access/bad-store.ts',
    'boundaries/dependencies',
    'data-access must not import ui',
  ],
  [
    'src/app/features/other/pages/bad-cross-feature.page.ts',
    'boundaries/dependencies',
    'a feature must not import another feature',
  ],
];

for (const [file, rule, why] of forbidden) {
  test(`forbidden: ${why}`, () => {
    assert.ok(rulesReportedFor(file).includes(rule), `expected ${rule} on ${file}`);
  });
}
