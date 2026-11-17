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
  ...boundariesConfig(__dirname),
]);
