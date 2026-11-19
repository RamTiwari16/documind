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

  try {
    for (let attempt = 0; ; attempt++) {
      await enterCredentials(page, who.email, who.password);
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
  } finally {
    // Whatever happened (a refused sign-in, a failure here, or a sign-in that worked but whose page then fails a later assertion in the test):
    // Playwright takes a snapshot of the page when a test fails and puts it in the report, and the typed password must not be in it.
    await clearSecret(page, 'Password');
  }
}

/**
 * Types the email and the password into the sign-in form, which has two steps: the email (then Continue), and the password. It does not press
 * Sign in. After a refused sign-in the form is still on its password step with the email in place, so Continue is only pressed on the first.
 * The labels are matched exactly: "Email" is also part of the button "Continue with email", and "Password" of "Show password".
 */
export async function enterCredentials(page: Page, email: string, password: string): Promise<void> {
  await page.getByLabel('Email', { exact: true }).fill(email);
  if (await page.getByRole('heading', { name: 'Welcome back' }).isVisible()) {
    await page.getByRole('button', { name: 'Continue with email' }).click();
  }

  await fillSecret(page, 'Password', password);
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
 * Puts a secret into a labelled field without Playwright knowing what it is. `fill()` writes the value into the step title ("Fill "...""),
 * which the HTML report keeps, and into the call log of its error; `evaluate()` titles the step "Evaluate" and keeps its arguments to itself.
 * Traces are off in CI (they would record the argument). The app's form listens to `input`, so that event is sent.
 * If it fails, the error says so without the value.
 */
async function fillSecret(page: Page, label: string, value: string): Promise<void> {
  try {
    await page.getByLabel(label, { exact: true }).evaluate((element, secret) => {
      const input = element as HTMLInputElement;
      input.value = secret;
      input.dispatchEvent(new Event('input', { bubbles: true }));
    }, value);
  } catch {
    throw new Error(`Could not type into the "${label}" field (the value is not shown).`);
  }
}

/**
 * Empties a secret field (best effort), so a page snapshot taken after a failure does not contain what was typed. After a sign-in that worked
 * the field is usually gone already (`count()` does not wait), and a field that vanishes meanwhile costs one second at most.
 */
async function clearSecret(page: Page, label: string): Promise<void> {
  const field = page.getByLabel(label, { exact: true });
  if ((await field.count().catch(() => 0)) === 0) {
    return;
  }

  await field
    .evaluate(
      (element) => {
        (element as HTMLInputElement).value = '';
      },
      undefined,
      { timeout: 1000 },
    )
    .catch(() => undefined);
}
