import { defineConfig, devices } from '@playwright/test';

/**
 * End-to-end tests (spec 8): a real browser against a running stack. Which stack is up to the caller:
 *  - CI: `docker compose up -d` (the app on http://localhost:4200, behind nginx), then `npx playwright test`.
 *  - On a machine without Docker: the .NET API (LocalDB) and `npm start` (the dev server proxies /api to it). That is enough for
 *    the sign-in and Viewer-restriction specs; upload, live status and a real answer need the whole compose stack. See e2e/README.md.
 *
 * Credentials come from the environment (E2E_*_EMAIL / E2E_*_PASSWORD), never from a file in git.
 */
export default defineConfig({
  testDir: 'e2e',
  // One worker: the specs share one database and one set of accounts, and the login rate limit is per address.
  workers: 1,
  fullyParallel: false,
  retries: process.env['CI'] ? 1 : 0,
  // CI signs in more often than the API's limit of 10 a minute allows, and a sign-in then waits out the rate limit (e2e/support/accounts.ts).
  // The API allows 10 sign-ins a minute and the suite signs in about 17 times: `signIn` may wait out a whole minute (a 429's Retry-After).
  timeout: process.env['CI'] ? 240_000 : 150_000,
  expect: { timeout: 10_000 },
  reporter: process.env['CI'] ? [['github'], ['html', { open: 'never' }]] : 'list',
  use: {
    baseURL: process.env['E2E_BASE_URL'] ?? 'http://localhost:4200',
    // A trace records every request and the DOM, including the password typed into the form and the access token. Locally that is the
    // developer's own throw-away account; in CI the report is uploaded as an artifact, so traces are off there.
    trace: process.env['CI'] ? 'off' : 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
});
