// Frontend architecture rules (spec section 4.4), shared by eslint.config.js and the architecture test
// in tools/boundaries.test.js. Patterns are relative to the root path passed to `boundariesConfig`.
const boundaries = require('eslint-plugin-boundaries');

// The bootstrap files that sit next to the folders below (main.ts, app.ts, app.config.ts, app.routes.ts, specs).
const files = [{ category: 'app-shell', pattern: ['src/main.ts', 'src/app/*.ts'] }];

const elements = [
  { type: 'core', pattern: 'src/app/core' },
  { type: 'shared', pattern: 'src/app/shared' },
  { type: 'feature-ui', pattern: 'src/app/features/*/ui', capture: ['feature'] },
  { type: 'feature-data-access', pattern: 'src/app/features/*/data-access', capture: ['feature'] },
  { type: 'feature-pages', pattern: 'src/app/features/*/pages', capture: ['feature'] },
];

const sameFeature = { feature: '{{ from.element.captured.feature }}' };

const policies = [
  {
    disallow: { to: { file: { categories: 'app-shell' } } },
    message: 'Only the app shell itself may import app.ts, app.config.ts or app.routes.ts.',
  },
  {
    from: { file: { categories: 'app-shell' } },
    allow: [
      { to: { file: { categories: 'app-shell' } } },
      {
        to: {
          element: {
            types: ['core', 'shared', 'feature-pages', 'feature-ui', 'feature-data-access'],
          },
        },
      },
    ],
  },
  {
    from: { element: { type: 'core' } },
    allow: { to: { element: { type: 'shared' } } },
    message: 'core/ may only depend on shared/, never on features/.',
  },
  {
    from: { element: { type: 'feature-ui' } },
    allow: { to: { element: { type: 'shared' } } },
    message:
      'ui/ components are presentational: they may only use shared/ (no data-access, pages or core).',
  },
  {
    from: { element: { type: 'feature-data-access' } },
    allow: { to: { element: { types: ['core', 'shared'] } } },
    message: 'data-access/ may only use core/ and shared/.',
  },
  {
    from: { element: { type: 'feature-pages' } },
    allow: [
      { to: { element: { types: ['core', 'shared'] } } },
      { to: { element: { type: 'feature-ui', captured: sameFeature } } },
      { to: { element: { type: 'feature-data-access', captured: sameFeature } } },
    ],
    message: 'pages/ may use core/, shared/ and the ui/ and data-access/ of the SAME feature only.',
  },
];

/** Presentational code never calls HTTP: no HttpClient (static or dynamic import), fetch or XMLHttpRequest. */
const noHttpInUi = {
  files: ['src/app/features/*/ui/**/*.ts', 'src/app/shared/**/*.ts'],
  rules: {
    'no-restricted-syntax': [
      'error',
      {
        selector: "ImportExpression[source.value='@angular/common/http']",
        message:
          'ui/ and shared/ code must not call HTTP. Do it in data-access/ and pass data in via input().',
      },
      {
        selector:
          "CallExpression[callee.name='fetch'], CallExpression[callee.property.name='fetch']",
        message:
          'ui/ and shared/ code must not call fetch(). Do it in data-access/ and pass data in via input().',
      },
      {
        selector: "NewExpression[callee.name='XMLHttpRequest']",
        message: 'ui/ and shared/ code must not use XMLHttpRequest. Do it in data-access/.',
      },
    ],
    'no-restricted-imports': [
      'error',
      {
        paths: [
          {
            name: '@angular/common/http',
            message:
              'ui/ and shared/ code must not call HTTP. Do it in data-access/ and pass data in via input().',
          },
        ],
      },
    ],
  },
};

function boundariesConfig(rootPath) {
  return [
    {
      files: ['**/*.ts'],
      plugins: { boundaries },
      settings: {
        'boundaries/root-path': rootPath,
        'boundaries/files': files,
        'boundaries/elements': elements,
        'import/resolver': { node: { extensions: ['.ts', '.js', '.json'] } },
      },
      rules: {
        'boundaries/dependencies': ['error', { default: 'disallow', policies }],
      },
    },
    noHttpInUi,
  ];
}

module.exports = { boundariesConfig, elements, policies };
