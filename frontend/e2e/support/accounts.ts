import type { APIRequestContext, Page } from '@playwright/test';

export type Who = 'admin' | 'manager' | 'viewer';

export interface Account {
  readonly email: string;
  readonly password: string;
}

/** The demo accounts (seeded by the API). Passwords come from the environment, never from a file in git. */
export function account(who: Who): Account {
  const key = who.toUpperCase();
  const password = process.env[`E2E_${key}_PASSWORD`];
  if (!password) {
    throw new Error(
      `Set E2E_${key}_PASSWORD (the Seed__${who.charAt(0).toUpperCase()}${who.slice(1)}Password value the API was started with). See e2e/README.md.`,
    );
  }

  return { email: process.env[`E2E_${key}_EMAIL`] ?? `${who}@documind.local`, password };
}

/**
 * Fills the login form and presses Sign in. Returns the access token the API issued (the app keeps it in memory, so only the response
 * has it), or an empty string when sign-in was refused.
 *
 * The API limits sign-ins to 10 a minute per address and a whole suite signs in about as often, so a 429 is waited out (for as long as
 * the server says) and tried once more, instead of failing a test that has nothing to do with rate limiting.
 */
export async function signIn(page: Page, who: Account, startAt = '/login'): Promise<string> {
  await page.goto(startAt);

  for (let attempt = 0; ; attempt++) {
    await page.getByLabel('Email').fill(who.email);
    await fillSecret(page, 'Password', who.password);
    const answer = page.waitForResponse(
      (r) => r.url().endsWith('/api/auth/login') && r.request().method() === 'POST',
    );
    await page.getByRole('button', { name: 'Sign in' }).click();
    const response = await answer;

    if (response.status() === 429 && attempt < 2) {
      const wait = Number(response.headers()['retry-after'] ?? '60');
      await page.waitForTimeout((Number.isFinite(wait) ? Math.min(wait, 70) : 60) * 1000 + 500);
      continue;
    }

    if (!response.ok()) {
      return '';
    }

    return ((await response.json()) as { accessToken: string }).accessToken;
  }
}

/** A token for API set-up from a test (it counts toward the login rate limit, so tests keep these few). */
export async function apiToken(request: APIRequestContext, who: Account): Promise<string> {
  const response = await request.post('/api/auth/login', {
    data: { email: who.email, password: who.password },
  });
  if (!response.ok()) {
    throw new Error(`API sign-in failed with ${response.status()}`);
  }

  return ((await response.json()) as { accessToken: string }).accessToken;
}

/**
 * Types a secret into a labelled field. If that fails, Playwright's error would print the typed value in its call log (and CI would put
 * it in the log and the report), so the failure is rethrown without it.
 */
async function fillSecret(page: Page, label: string, value: string): Promise<void> {
  try {
    await page.getByLabel(label).fill(value);
  } catch {
    throw new Error(`Could not type into the "${label}" field (the value is not shown).`);
  }
}
