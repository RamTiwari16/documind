import { expect, test, type Page } from '@playwright/test';
import { account, signIn } from './support/accounts';

// The Settings page (M5, criterion A4): what the assistant remembers and what it knows about the person. These need a real browser: jsdom has
// no layout, no focus rules and no real navigation.
//
// What runs against what:
//  - The first test uses the REAL API (a Viewer has no memories: they are created only by the chat, on request).
//  - The others answer `GET` / `DELETE /api/me/memories` with `page.route`, so a list, a hostile text, a failure and a long word can be shown
//    without a model: the page and its client are what is under test, the server side has its own tests (N1).

interface MemoryRow {
  id: string;
  text: string;
  createdAt: string;
}

const HOSTILE = '<img src=x onerror="window.__pwned=true"> prefers tables';
const LONG_WORD = 'Unbroken'.repeat(24); // 192 characters, no space to break at (a memory may be 200)
const FIRST = 'Prefers short answers';
const THIRD = 'Answer in Hindi when I write in Hindi';

/** Oldest first, as the API sends them. */
const memories: MemoryRow[] = [
  { id: '8f14e45f-ceea-467a-9575-1e6a1c0a5d01', text: FIRST, createdAt: '2026-06-10T09:00:00Z' },
  { id: '9a24e45f-ceea-467a-9575-1e6a1c0a5d02', text: HOSTILE, createdAt: '2026-06-12T09:00:00Z' },
  { id: '7b34e45f-ceea-467a-9575-1e6a1c0a5d03', text: THIRD, createdAt: '2026-06-14T09:00:00Z' },
];

/**
 * Answers the memories API from `initial`. A delete is answered with `state.deleteStatus` (204 removes the memory from what a later GET
 * returns). `deleted` collects the ids that were asked for, so a test can say "nothing was sent" or "exactly this".
 */
async function mockMemories(page: Page, initial: MemoryRow[]) {
  const current = [...initial];
  const deleted: string[] = [];
  const state = { deleteStatus: 204 };

  await page.route(
    (url) => url.pathname === '/api/me/memories',
    async (route) => {
      if (route.request().method() === 'GET') {
        await route.fulfill({ json: current });
      } else {
        await route.fallback();
      }
    },
  );
  await page.route(
    (url) => url.pathname.startsWith('/api/me/memories/'),
    async (route) => {
      if (route.request().method() !== 'DELETE') {
        await route.fallback();
        return;
      }

      const id = new URL(route.request().url()).pathname.split('/').pop() ?? '';
      deleted.push(id);
      if (state.deleteStatus === 204) {
        const at = current.findIndex((memory) => memory.id === id);
        if (at >= 0) {
          current.splice(at, 1);
        }

        await route.fulfill({ status: 204 });
      } else {
        await route.fulfill({
          status: state.deleteStatus,
          contentType: 'application/problem+json',
          body: JSON.stringify({ detail: 'The memory could not be deleted right now.' }),
        });
      }
    },
  );

  return { deleted, state };
}

const rowsOf = (page: Page) => page.locator('app-memory-list li');
const dialogOf = (page: Page) => page.getByRole('dialog');

/** The left edge of the pill that slides behind the active tab, and of a tab (see theme-and-tabs.spec.ts). */
const pillLeft = (page: Page) =>
  page.evaluate(() => document.querySelector('nav .pill')?.getBoundingClientRect().left ?? null);
const tabLeft = (page: Page, name: string) =>
  page.getByRole('link', { name, exact: true }).evaluate((a) => a.getBoundingClientRect().left);

/** The same measurement as screens-look.spec.ts: where the title and the first card start, so every screen lines up with the others. */
const measure = (page: Page) =>
  page.evaluate(() => {
    const h1 = document.querySelector('h1') as HTMLElement;
    const card = document.querySelector('.dm-card, app-folder-list li') as HTMLElement;
    return {
      title: h1.getBoundingClientRect().left,
      card: card.getBoundingClientRect().left,
      top: h1.getBoundingClientRect().top,
    };
  });

test.describe('Settings for a Viewer, against the real API', () => {
  test('is reached from the Settings tab, shows who the assistant thinks the person is (never an e-mail), and says there are no memories yet', async ({
    page,
    request,
  }) => {
    const who = account('viewer');
    const token = await signIn(page, who);
    // A memory left behind by somebody trying the chat by hand would make "empty" untrue: clear the demo account's own list first, through
    // the real API (which also proves the endpoints are there for a Viewer).
    const auth = { Authorization: `Bearer ${token}` };
    const existing = await request.get('/api/me/memories', { headers: auth });
    expect(existing.status()).toBe(200);
    for (const memory of (await existing.json()) as MemoryRow[]) {
      const removed = await request.delete(`/api/me/memories/${memory.id}`, { headers: auth });
      expect(removed.status()).toBe(204);
    }

    const nav = page.getByRole('navigation', { name: 'Main' });
    await expect(nav.getByRole('link')).toHaveText(['Chat', 'Folders', 'Settings']);
    await nav.getByRole('link', { name: 'Settings', exact: true }).click();

    await expect(page).toHaveURL(/\/settings$/);
    await expect(page).toHaveTitle('Settings · DocuMind');
    await expect(page.getByRole('heading', { name: 'Settings', exact: true })).toBeVisible();
    await expect(nav.getByRole('link', { name: 'Settings', exact: true })).toHaveAttribute(
      'aria-current',
      'page',
    );

    // The pill moved to the new tab and stopped there.
    await page.waitForTimeout(900);
    expect(await pillLeft(page)).toBeCloseTo(await tabLeft(page, 'Settings'), 0);

    // What the assistant remembers: nothing yet, and how to change that.
    await expect(rowsOf(page)).toHaveCount(0);
    await expect(page.locator('app-empty-state')).toContainText(
      'Remember that I prefer short answers',
    );

    // What it knows: the four facts, and not the e-mail address.
    const about = page.getByRole('region', { name: /what the assistant knows about you/i });
    await expect(about).toBeVisible();
    await expect(about).toContainText('Vidya Viewer');
    await expect(about).toContainText('Viewer');
    for (const label of ['Name', 'Role', 'Department', 'Language']) {
      await expect(about.getByText(label, { exact: true })).toBeVisible();
    }
    await expect(page.locator('main')).not.toContainText('@');
    await expect(page.locator('main')).not.toContainText(who.email);
  });
});

test.describe('the list of memories', () => {
  test('shows three memories oldest first with their dates, and a text that is HTML is shown as text', async ({
    page,
  }) => {
    await mockMemories(page, memories);
    await signIn(page, account('viewer'));
    await page.goto('/settings');

    const rows = rowsOf(page);
    await expect(rows).toHaveCount(3);
    await expect(rows.nth(0)).toContainText(FIRST);
    await expect(rows.nth(1)).toContainText(HOSTILE);
    await expect(rows.nth(2)).toContainText(THIRD);
    await expect(page.getByText('3 of 20')).toBeVisible();
    await expect(page.locator('app-empty-state')).toHaveCount(0);

    // Each memory has a date a person can read, and a delete button that says which memory it deletes.
    for (let i = 0; i < 3; i++) {
      await expect(rows.nth(i).locator('time')).toHaveAttribute('datetime', /^2026-06-1\d/);
      await expect(rows.nth(i).locator('time')).toContainText('2026');
      await expect(rows.nth(i).getByRole('button')).toHaveAttribute('aria-label', /^Delete/);
    }
    await expect(rows.nth(1).getByRole('button')).toHaveAttribute('aria-label', /prefers tables/);

    // The hostile text made no element and ran nothing.
    await expect(page.locator('main img')).toHaveCount(0);
    expect(
      await page.evaluate(() => (window as unknown as Record<string, unknown>)['__pwned']),
    ).toBeUndefined();
    expect(await page.evaluate(() => document.querySelectorAll('[onerror]').length)).toBe(0);
  });

  test('asks before deleting, removes the row once the server says so, updates the count, keeps keyboard focus on the page, and logs no console error', async ({
    page,
  }) => {
    const { deleted } = await mockMemories(page, memories);
    await signIn(page, account('viewer'));
    // Only what happens from here on counts: the sign-in page's own refresh (a 401 before anybody is signed in) is logged by the browser.
    const problems: string[] = [];
    page.on('console', (message) => {
      if (message.type() === 'error') {
        problems.push(message.text());
      }
    });
    page.on('pageerror', (error) => problems.push(error.message));

    await page
      .getByRole('navigation', { name: 'Main' })
      .getByRole('link', { name: 'Settings' })
      .click();
    const rows = rowsOf(page);
    await expect(rows).toHaveCount(3);
    const row = rows.filter({ hasText: FIRST });

    // Cancel: nothing is sent, and the row is still there.
    await row.getByRole('button').click();
    await expect(dialogOf(page)).toContainText(FIRST);
    await dialogOf(page).getByRole('button', { name: 'Cancel' }).click();
    await expect(dialogOf(page)).toBeHidden();
    expect(deleted).toEqual([]);
    await expect(rows).toHaveCount(3);

    // Confirm: the row goes, the count follows, and the DELETE named exactly that memory.
    await row.getByRole('button').click();
    await dialogOf(page).getByRole('button', { name: 'Delete', exact: true }).click();
    await expect(row).toHaveCount(0);
    await expect(rows).toHaveCount(2);
    await expect(page.getByText('2 of 20')).toBeVisible();
    expect(deleted).toEqual([memories[0]?.id]);

    // The row that had the focus is gone: the focus did not fall onto the page body.
    await expect
      .poll(() => page.evaluate(() => document.activeElement?.tagName ?? 'NONE'))
      .not.toBe('BODY');
    expect(
      await page.evaluate(() => document.querySelector('main')?.contains(document.activeElement)),
    ).toBe(true);

    // The last one: the empty state comes back with its hint.
    for (const memory of memories.slice(1)) {
      await rows.filter({ hasText: memory.text }).getByRole('button').click();
      await dialogOf(page).getByRole('button', { name: 'Delete', exact: true }).click();
      await expect(rows.filter({ hasText: memory.text })).toHaveCount(0);
    }
    await expect(page.locator('app-empty-state')).toContainText(
      'Remember that I prefer short answers',
    );
    expect(deleted).toEqual(memories.map((memory) => memory.id));

    expect(problems).toEqual([]);
  });

  test('keeps the row and shows an alert when a delete fails, and counts a 404 as already gone', async ({
    page,
  }) => {
    const { state } = await mockMemories(page, memories);
    await signIn(page, account('viewer'));
    await page.goto('/settings');
    const rows = rowsOf(page);
    await expect(rows).toHaveCount(3);
    const row = rows.filter({ hasText: FIRST });

    state.deleteStatus = 500;
    await row.getByRole('button').click();
    await dialogOf(page).getByRole('button', { name: 'Delete', exact: true }).click();

    await expect(page.getByRole('alert')).toContainText(
      'The memory could not be deleted right now.',
    );
    await expect(rows).toHaveCount(3);
    await expect(page.getByText('3 of 20')).toBeVisible();
    await expect(row.getByRole('button')).toBeEnabled();

    // Somebody (or another tab) deleted it meanwhile: the server says 404, and the page agrees it is gone, with no complaint.
    state.deleteStatus = 404;
    await row.getByRole('button').click();
    await dialogOf(page).getByRole('button', { name: 'Delete', exact: true }).click();

    await expect(row).toHaveCount(0);
    await expect(rows).toHaveCount(2);
    await expect(page.getByRole('alert')).toHaveCount(0);
  });
});

test.describe('the look of Settings', () => {
  test('starts its title and its first card where Folders does, and fits a phone with nothing scrolling sideways', async ({
    page,
  }) => {
    await mockMemories(page, [
      ...memories,
      {
        id: '5c44e45f-ceea-467a-9575-1e6a1c0a5d04',
        text: LONG_WORD,
        createdAt: '2026-06-15T09:00:00Z',
      },
    ]);
    await signIn(page, account('viewer'));

    await test.step('title and first card line up with Folders', async () => {
      const seen: { path: string; title: number; card: number; top: number }[] = [];
      for (const { path, heading } of [
        { path: '/folders', heading: 'Folders' },
        { path: '/settings', heading: 'Settings' },
      ]) {
        await page.goto(path);
        await expect(page.getByRole('heading', { name: heading, exact: true })).toBeVisible();
        await page.waitForTimeout(800); // the entrances are over
        seen.push({ path, ...(await measure(page)) });
      }

      const folders = seen[0];
      const settings = seen[1];
      expect(folders).toBeDefined();
      expect(settings?.title, 'title').toBeCloseTo(folders?.title ?? NaN, 0);
      expect(settings?.card, 'first card').toBeCloseTo(folders?.card ?? NaN, 0);
      expect(settings?.top, 'title top').toBeCloseTo(folders?.top ?? NaN, 0);
    });

    await test.step('a phone: no sideways scroll, and the long memory keeps its delete button on screen', async () => {
      await page.setViewportSize({ width: 360, height: 740 });
      await page.goto('/settings');
      await expect(page.getByRole('heading', { name: 'Settings', exact: true })).toBeVisible();
      await expect(rowsOf(page)).toHaveCount(4);
      await page.waitForTimeout(500);

      expect(
        await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
      ).toBe(true);
      // The long row sits below the fold on a phone, so bring it into view first: the point
      // here is that the long word does not push the button off the SIDE of the screen.
      const button = rowsOf(page).filter({ hasText: LONG_WORD }).getByRole('button');
      await button.scrollIntoViewIfNeeded();
      await expect(button).toBeInViewport();
      const box = await button.boundingBox();
      expect(box, 'the delete button has a box').not.toBeNull();
      expect(box?.x ?? -1, 'left edge on screen').toBeGreaterThanOrEqual(0);
      expect((box?.x ?? 0) + (box?.width ?? 0), 'right edge on screen').toBeLessThanOrEqual(360);
    });
  });
});

test.describe('Settings for an Admin', () => {
  test('is a tab for an Admin too, between Folders and the admin pages, and works the same', async ({
    page,
  }) => {
    await mockMemories(page, []);
    await signIn(page, account('admin'));

    const nav = page.getByRole('navigation', { name: 'Main' });
    await expect(nav.getByRole('link')).toHaveText([
      'Chat',
      'Folders',
      'Settings',
      'Users',
      'Permissions',
      'Audit',
    ]);
    await nav.getByRole('link', { name: 'Settings', exact: true }).click();

    await expect(page).toHaveURL(/\/settings$/);
    await expect(page.getByRole('heading', { name: 'Settings', exact: true })).toBeVisible();
    await expect(page.locator('app-empty-state')).toContainText(
      'Remember that I prefer short answers',
    );
    await expect(
      page.getByRole('region', { name: /what the assistant knows about you/i }),
    ).toContainText('Admin');
  });
});
