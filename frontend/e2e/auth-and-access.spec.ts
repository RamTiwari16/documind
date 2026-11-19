import { expect, test } from '@playwright/test';
import { account, enterCredentials, signIn } from './support/accounts';

// Sign-in, sessions and what each role may reach (spec 6 components 13 and 14, acceptance A1, A4, A6).
// Needs only the API and the app, no Docker: see e2e/README.md. The server decides; the screens only follow.

test.describe('signing in', () => {
  test('a signed-out visitor is sent to the login page, and back to the page they wanted after signing in', async ({
    page,
  }) => {
    await page.goto('/chat');
    await expect(page).toHaveURL(/\/login\?returnUrl=%2Fchat$/);

    await signIn(page, account('viewer'), page.url());

    await expect(page).toHaveURL(/\/chat$/);
    await expect(page.getByRole('heading', { name: 'Ask about your documents' })).toBeVisible();
  });

  test('while a sign-in is being checked the page shows the thinking orb, drawn under the nginx policy with nothing refused, and does not move', async ({
    page,
  }) => {
    // A Content-Security-Policy violation is reported as a console error, so this also proves the orb needs nothing the policy forbids.
    const problems: string[] = [];
    page.on('console', (message) => {
      // The 401 is the page asking, before anybody is signed in, whether a session cookie exists.
      if (message.type() === 'error' && !/status of 401/.test(message.text())) {
        problems.push(message.text());
      }
    });
    page.on('pageerror', (error) => problems.push(error.message));
    await page.route('**/api/auth/login', () => undefined); // never answered: the sign-in stays "being checked"

    await page.goto('/login');
    await expect(page.locator('app-thinking-orb')).toHaveCount(0); // no orb at rest
    await enterCredentials(page, 'someone@example.test', 'typed-but-never-sent-anywhere');
    await page.getByRole('button', { name: 'Sign in' }).click();

    // Said in words by the live region that is in the page from the start, and shown by the card with the orb (which is hidden from readers).
    await expect(page.getByRole('status').filter({ hasText: 'Signing you in' })).toHaveCount(1);
    await expect(page.locator('.overlay app-thinking-orb canvas')).toBeVisible();
    await expect(page.locator('app-thinking-orb .fallback')).toHaveCount(0); // the real orb, not the plain disc
    // Focus moved between the steps: the page must not have been scrolled by it (it was, once, by the background shapes it crops).
    expect(
      await page.evaluate(() => {
        const main = document.querySelector('main')?.getBoundingClientRect();
        return [main?.x, main?.y];
      }),
    ).toEqual([0, 0]);
    expect(problems).toEqual([]);
  });

  test('the keyboard alone signs in: Enter in the email field goes on, Enter in the password field sends it', async ({
    page,
  }) => {
    await page.route('**/api/auth/login', () => undefined); // never answered; the request is what is looked for
    await page.goto('/login');
    const email = page.getByLabel('Email', { exact: true });
    const password = page.getByLabel('Password', { exact: true });

    await email.fill('someone@example.test');
    await email.press('Enter');
    await expect(page.getByRole('heading', { name: 'Enter your password' })).toBeVisible();
    await expect(password).toBeFocused(); // the cursor is already where the next key goes

    const sent = page.waitForRequest(
      (request) => request.url().endsWith('/api/auth/login') && request.method() === 'POST',
    );
    await enterCredentials(page, 'someone@example.test', 'typed-but-never-sent-anywhere');
    await password.press('Enter'); // implicit submission, through a button that was out of reach until there was a password
    await sent;
  });

  test('a wrong password gets one generic message and does not sign in', async ({ page }) => {
    await page.goto('/login');
    await enterCredentials(page, account('viewer').email, 'definitely-not-the-password');
    await page.getByRole('button', { name: 'Sign in' }).click();

    await expect(page.getByRole('alert')).toContainText('email or password is not correct');
    await expect(page).toHaveURL(/\/login/);
    await expect(page.getByLabel('Password', { exact: true })).toHaveValue(''); // a refused password is not kept on screen
  });

  test('a returnUrl that points at another site is ignored (A4)', async ({ page, baseURL }) => {
    await signIn(page, account('viewer'), '/login?returnUrl=//evil.example/steal');

    await expect(page).toHaveURL(/\/chat$/);
    expect(new URL(page.url()).origin).toBe(new URL(baseURL ?? 'http://localhost:4200').origin);
  });
});

test.describe('the session', () => {
  test('survives a reload (the refresh cookie), and sign-out ends it', async ({ page }) => {
    await signIn(page, account('viewer'));
    await expect(page).toHaveURL(/\/chat$/);

    await page.reload();
    await expect(page).toHaveURL(/\/chat$/); // restored without the login page

    await page.getByRole('button', { name: 'Account menu' }).click();
    const signedOut = page.waitForResponse(
      (r) => r.url().endsWith('/api/auth/logout') && r.request().method() === 'POST',
    );
    await page.getByRole('menuitem', { name: 'Sign out' }).click();
    await expect(page).toHaveURL(/\/login/); // the app leaves at once, without waiting for the server ...
    expect((await signedOut).status()).toBe(204); // ... and once the server has answered, the refresh cookie is revoked

    await page.goto('/chat');
    await expect(page).toHaveURL(/\/login\?returnUrl=%2Fchat$/);
  });

  test('keeps the access token out of storage and cookies, and the refresh cookie out of reach of scripts (A1)', async ({
    page,
    context,
  }) => {
    const token = await signIn(page, account('viewer'));
    await expect(page).toHaveURL(/\/chat$/);

    const inPage = await page.evaluate(() => ({
      local: JSON.stringify({ ...localStorage }),
      session: JSON.stringify({ ...sessionStorage }),
      cookie: document.cookie,
      url: location.href,
    }));
    expect(token.length).toBeGreaterThan(20);
    for (const place of Object.values(inPage)) {
      expect(place).not.toContain(token);
      expect(place).not.toContain('eyJ'); // the start of any JWT
    }

    const refresh = (await context.cookies()).find((c) => c.name === 'documind_refresh');
    expect(refresh?.httpOnly).toBe(true);
    expect(refresh?.sameSite).toBe('Strict');
    expect(inPage.cookie).not.toContain('documind_refresh');
  });
});

test.describe('a Viewer (A6)', () => {
  test('is offered no admin pages, is told "not allowed" for their addresses, and the API itself answers 403', async ({
    page,
    request,
  }) => {
    const token = await signIn(page, account('viewer'));
    await expect(page).toHaveURL(/\/chat$/);

    const nav = page.getByRole('navigation', { name: 'Main' });
    await expect(nav.getByRole('link', { name: 'Chat' })).toBeVisible();
    await expect(nav.getByRole('link', { name: /Users|Permissions|Audit/ })).toHaveCount(0);

    await page.goto('/admin/users');
    await expect(
      page.getByRole('heading', { name: 'You do not have access to that page' }),
    ).toBeVisible();

    // The page hiding things is a courtesy. The server is the gate:
    for (const path of ['/api/admin/users', '/api/admin/audit']) {
      const response = await request.get(path, { headers: { Authorization: `Bearer ${token}` } });
      expect(response.status(), path).toBe(403);
    }
  });

  test('sees only the folders they were given, and cannot upload to a read-only one', async ({
    page,
  }) => {
    await signIn(page, account('viewer'));

    await page.getByRole('link', { name: 'Folders' }).click();
    await expect(page.getByRole('link', { name: 'Public Circulars' })).toBeVisible();
    await expect(page.getByRole('link', { name: 'Internal Policies' })).toHaveCount(0);
    await expect(page.getByText('Read only')).toBeVisible();
    await expect(page.getByRole('heading', { name: 'New folder' })).toHaveCount(0);

    await page.getByRole('link', { name: 'Public Circulars' }).click();
    await expect(page.getByText('You can read this folder but not add to it.')).toBeVisible();
    await expect(page.getByRole('button', { name: 'Choose PDF files' })).toHaveCount(0);
  });
});

test.describe('a Manager', () => {
  test('can upload where they have Write, not where they only have Read, and is kept out of the admin area', async ({
    page,
  }) => {
    await signIn(page, account('manager'));

    await page.getByRole('link', { name: 'Folders' }).click();
    await page.getByRole('link', { name: 'Public Circulars' }).click();
    await expect(page.getByRole('button', { name: 'Choose PDF files' })).toBeVisible();

    await page.getByRole('link', { name: 'All folders' }).click();
    await page.getByRole('link', { name: 'Internal Policies' }).click();
    await expect(page.getByText('You can read this folder but not add to it.')).toBeVisible();

    await page.goto('/admin/audit');
    await expect(
      page.getByRole('heading', { name: 'You do not have access to that page' }),
    ).toBeVisible();
  });
});

test.describe('an Admin', () => {
  test('reaches the admin pages, and the audit log shows the sign-ins of these tests', async ({
    page,
  }) => {
    await signIn(page, account('admin'));
    await expect(page).toHaveURL(/\/chat$/);

    await page.getByRole('link', { name: 'Users' }).click();
    await expect(page.getByRole('heading', { name: 'Users' })).toBeVisible();
    await expect(page.getByRole('cell', { name: 'viewer@documind.local' })).toBeVisible();

    await page.getByRole('link', { name: 'Permissions' }).click();
    await page.getByLabel('Folder').selectOption({ label: 'Public Circulars' });
    await expect(page.getByRole('cell', { name: /^Vidya Viewer/ })).toBeVisible();

    await page.getByRole('link', { name: 'Audit' }).click();
    await page.getByLabel('Action starts with').fill('auth.');
    await page.getByRole('button', { name: 'Apply' }).click();
    await expect(page.getByRole('cell', { name: /^auth\./ }).first()).toBeVisible();
  });
});
