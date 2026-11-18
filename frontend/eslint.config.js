// @ts-check
const eslint = require('@eslint/js');
const { defineConfig } = require('eslint/config');
const tseslint = require('typescript-eslint');
const angular = require('angular-eslint');
const { boundariesConfig } = require('./eslint.boundaries.js');

module.exports = defineConfig([
  // The generated API client and its models (orval, ADR-015) are regenerated, never edited: CI fails on a diff instead of linting them.
  {
    ignores: [
      'tools/**',
      'dist/**',
      '.angular/**',
      'src/app/core/api/generated/**',
      'src/app/shared/api/models/**',
      'e2e/**',
    ],
  },
  {
    files: ['**/*.ts'],
    extends: [
      eslint.configs.recommended,
      tseslint.configs.recommended,
      tseslint.configs.stylistic,
      angular.configs.tsRecommended,
    ],
    processor: angular.processInlineTemplates,
    rules: {
      '@angular-eslint/directive-selector': [
        'error',
        {
          type: 'attribute',
          prefix: 'app',
          style: 'camelCase',
        },
      ],
      '@angular-eslint/component-selector': [
        'error',
        {
          type: 'element',
          prefix: 'app',
          style: 'kebab-case',
        },
      ],
    },
  },
  {
    files: ['**/*.html'],
    extends: [angular.configs.templateRecommended, angular.configs.templateAccessibility],
    rules: {},
  },
  // Sinks that turn text into markup or opt out of Angular's sanitiser (ADR-014). A model's answer and every server string is text; the one
  // place that builds DOM from it is shared/markdown, and it uses a DocumentFragment, not these. Specs may inspect `innerHTML`.
  // (tools/security-rules.test.js scans for the same things as a second, text-based line of defence.)
  {
    files: ['src/**/*.ts'],
    ignores: ['**/*.spec.ts'],
    rules: {
      'no-restricted-properties': [
        'error',
        ...[
          'innerHTML',
          'outerHTML',
          'insertAdjacentHTML',
          'createContextualFragment',
          'setHTMLUnsafe',
          'parseHTMLUnsafe',
          'srcdoc',
        ].map((property) => ({
          property,
          message:
            'Do not turn text into markup: use text interpolation, or the DocumentFragment from shared/markdown (ADR-014).',
        })),
        ...[
          'bypassSecurityTrustHtml',
          'bypassSecurityTrustScript',
          'bypassSecurityTrustStyle',
          'bypassSecurityTrustUrl',
          'bypassSecurityTrustResourceUrl',
        ].map((property) => ({
          property,
          message: "Do not opt out of Angular's sanitiser (ADR-014).",
        })),
        {
          object: 'document',
          property: 'write',
          message: 'document.write turns text into markup.',
        },
        {
          object: 'document',
          property: 'writeln',
          message: 'document.writeln turns text into markup.',
        },
      ],
    },
  },
  ...boundariesConfig(__dirname),
]);
