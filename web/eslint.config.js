import { defineConfig } from 'eslint/config';
import tseslint from 'typescript-eslint';

// Import allowlists for code under src/. A bare specifier is rejected unless it
// is exactly one of the listed specifiers, so bare `react-dom`, subpaths such
// as `react/jsx-runtime` and every other package fail; relative specifiers
// (./, ../) always pass. Matching is case-sensitive.
const APP_IMPORTS = '^(?!(?:react|react-dom/client|openapi-fetch)$|\\.\\.?/)';
const TEST_IMPORTS =
  '^(?!(?:react|react-dom/client|openapi-fetch|vitest|@testing-library/react)$|\\.\\.?/)';

export default defineConfig([
  {
    // Build output and generated artefacts. ESLint ignores src/api/schema.d.ts;
    // tsc loads its types to check client code without checking the file itself.
    ignores: [
      'dist/',
      'openapi/',
      'src/api/schema.d.ts',
      'playwright-report/',
      'test-results/',
      'blob-report/',
    ],
  },
  {
    // Configuration files, scripts and e2e specs are ESM JavaScript.
    files: ['**/*.{js,mjs,ts,tsx}'],
    languageOptions: {
      ecmaVersion: 2022,
      sourceType: 'module',
    },
  },
  // The non-type-checked strict set, so linting never builds a TypeScript program.
  ...tseslint.configs.strict,
  {
    files: ['src/**/*.{ts,tsx}'],
    rules: {
      '@typescript-eslint/no-explicit-any': 'error',
      'no-restricted-imports': [
        'error',
        {
          patterns: [
            {
              regex: APP_IMPORTS,
              caseSensitive: true,
              message:
                'Application code may import only react, react-dom/client, openapi-fetch and relative paths; UI and CSS libraries, icon packs, fonts, CSS-in-JS, routers and SQL drivers are barred.',
            },
          ],
        },
      ],
    },
  },
  {
    // Later entry: replaces the application allowlist for test files, which also
    // need the test runner and React Testing Library.
    files: ['src/**/*.test.{ts,tsx}'],
    rules: {
      'no-restricted-imports': [
        'error',
        {
          patterns: [
            {
              regex: TEST_IMPORTS,
              caseSensitive: true,
              message:
                'Tests may import only react, react-dom/client, openapi-fetch, vitest, @testing-library/react and relative paths.',
            },
          ],
        },
      ],
    },
  },
]);
