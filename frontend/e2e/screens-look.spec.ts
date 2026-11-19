import { expect, test, type Page } from '@playwright/test';
import { account, signIn } from './support/accounts';

// The look of Folders, a folder's documents, Permissions and Audit (ADR-016), and that they line up with each other and with Users. These need a
// real browser: jsdom has no layout.

const PAGES = [
  { path: '/folders', heading: 'Folders' },
  { path: '/admin/users', heading: 'Users' },
  { path: '/admin/permissions', heading: 'Folder permissions' },
  { path: '/admin/audit', heading: 'Audit log' },
];

const noSidewaysScroll = (page: Page) =>
  page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth);

test.describe('the list screens line up', () => {
  test('every screen starts its title, and its first card, at the same place', async ({ page }) => {
    await signIn(page, account('admin'));

    const seen: { path: string; title: number; card: number; top: number }[] = [];
    for (const { path, heading } of PAGES) {
      await page.goto(path);
      await expect(page.getByRole('heading', { name: heading, exact: true })).toBeVisible();
      await page.waitForTimeout(800); // the entrances are over
      seen.push(
        await page.evaluate((where) => {
          const h1 = document.querySelector('h1') as HTMLElement;
          const card = document.querySelector('.dm-card, app-folder-list li') as HTMLElement;
          return {
            path: where,
            title: h1.getBoundingClientRect().left,
            card: card.getBoundingClientRect().left,
            top: h1.getBoundingClientRect().top,
          };
        }, path),
      );
    }

    const first = seen[0] ?? { title: NaN, card: NaN, top: NaN, path: '' };
    for (const row of seen) {
      expect(row.title, row.path).toBeCloseTo(first.title, 0);
      expect(row.card, row.path).toBeCloseTo(first.card, 0);
      expect(row.top, row.path).toBeCloseTo(first.top, 0);
    }
  });

  test('every screen fits a phone, with nothing making the page scroll sideways', async ({
    page,
  }) => {
    await page.setViewportSize({ width: 360, height: 740 });
    await signIn(page, account('admin'));

    for (const { path, heading } of [...PAGES, { path: '/admin/users', heading: 'Users' }]) {
      await page.goto(path);
      await expect(page.getByRole('heading', { name: heading, exact: true })).toBeVisible();
      await page.waitForTimeout(500);
      expect(await noSidewaysScroll(page), path).toBe(true);
    }
  });
});

test.describe('Folders', () => {
  test('are cards: one link each, a chip for what you may do, and a lift when you point at one', async ({
    page,
  }) => {
    await signIn(page, account('viewer'));
    await page.goto('/folders');
    const cards = page.locator('app-folder-list li');
    await expect(cards.first()).toBeVisible();
    await page.waitForTimeout(900);

    const count = await cards.count();
    expect(count).toBeGreaterThan(0);
    for (let i = 0; i < count; i++) {
      await expect(cards.nth(i).getByRole('link')).toHaveCount(1);
      await expect(cards.nth(i).locator('.dm-chip')).toHaveText(/Read only|You can upload/);
    }

    const before = await cards.first().evaluate((li) => getComputedStyle(li).transform);
    await cards.first().hover();
    await page.waitForTimeout(500);
    const after = await cards.first().evaluate((li) => getComputedStyle(li).transform);
    expect(before).toBe('none');
    expect(after).not.toBe('none'); // translateY(-3px)
  });

  test('a whole card is the link: pressing its corner opens the folder', async ({ page }) => {
    await signIn(page, account('viewer'));
    await page.goto('/folders');
    const card = page.locator('app-folder-list li', { hasText: 'Public Circulars' });
    await expect(card).toBeVisible();
    await page.waitForTimeout(900);

    const box = (await card.boundingBox()) as {
      x: number;
      y: number;
      width: number;
      height: number;
    };
    await page.mouse.click(box.x + box.width - 6, box.y + box.height - 6);

    await expect(page).toHaveURL(/\/folders\/[0-9a-f-]{36}$/);
    await expect(page.getByRole('heading', { name: 'Public Circulars' })).toBeVisible();
  });
});

test.describe("A folder's documents", () => {
  test('have a header with counts, an upload card (with Write) and a table with status chips', async ({
    page,
  }) => {
    await signIn(page, account('manager'));
    await page.goto('/folders');
    await page.getByRole('link', { name: 'Public Circulars' }).click();
    await expect(page.getByRole('heading', { name: 'Public Circulars' })).toBeVisible();

    await expect(page.locator('.dm-stat')).toHaveCount(4);
    await expect(page.getByRole('group', { name: 'Documents in this folder' })).toBeVisible();
    await expect(page.locator('app-upload-panel .drop')).toBeVisible();
    const drop = await page.locator('app-upload-panel .drop').evaluate((el) => {
      const style = getComputedStyle(el);
      return { style: style.borderTopStyle, width: style.borderTopWidth };
    });
    expect(drop).toEqual({ style: 'dashed', width: '2px' });
  });

  test('lighten the drop zone when a file is dragged over it', async ({ page }) => {
    await signIn(page, account('manager'));
    await page.goto('/folders');
    await page.getByRole('link', { name: 'Public Circulars' }).click();
    const drop = page.locator('app-upload-panel .drop');
    await expect(drop).toBeVisible();
    await page.waitForTimeout(800);

    const rest = await drop.evaluate((el) => getComputedStyle(el).borderTopStyle);
    await drop.dispatchEvent('dragover');
    await page.waitForTimeout(400);
    const over = await drop.evaluate((el) => getComputedStyle(el).borderTopStyle);

    expect(rest).toBe('dashed');
    expect(over).toBe('solid');
  });
});

test.describe('Permissions', () => {
  test('keep the person, the access level and the Add button on one line, and say when there is something to save', async ({
    page,
  }) => {
    await signIn(page, account('admin'));
    await page.goto('/admin/permissions');
    await page.getByLabel('Folder').selectOption({ label: 'Public Circulars' }); // one match: nothing else on the page is labelled "folder"
    await expect(page.locator('app-grants-editor')).toBeVisible();
    await page.waitForTimeout(700);

    // The add bar: the three controls share a bottom edge (a form that wraps unevenly is the misalignment people notice first).
    const bar = page.locator('app-grants-editor .add');
    if (await bar.count()) {
      const bottoms = await bar.evaluate((el) =>
        ['#grant-user', '#grant-level', 'button'].map(
          (selector) => (el.querySelector(selector) as HTMLElement).getBoundingClientRect().bottom,
        ),
      );
      for (const bottom of bottoms) {
        expect(Math.abs(bottom - (bottoms[0] ?? NaN))).toBeLessThanOrEqual(3);
      }
    }

    await expect(page.locator('.bar [role=status]')).toHaveCount(0);
    const remove = page.locator('app-grants-editor tbody button').first();
    if (await remove.count()) {
      await remove.click();
      await expect(page.locator('.bar .state.dirty')).toContainText('unsaved changes');
    }
  });
});

test.describe('Audit', () => {
  test('lays the filters out on one row, level with each other, and shows results as chips', async ({
    page,
  }) => {
    await signIn(page, account('admin'));
    await page.goto('/admin/audit');
    await expect(page.locator('app-audit-table tbody tr').first()).toBeVisible();
    await page.waitForTimeout(800);

    const tops = await page
      .locator('app-audit-filter-form mat-form-field')
      .evaluateAll((els) => els.map((el) => el.getBoundingClientRect().top));
    expect(tops).toHaveLength(4);
    for (const top of tops) {
      expect(Math.abs(top - (tops[0] ?? NaN))).toBeLessThanOrEqual(2);
    }

    // The four fields fill the card: the last one ends where the card's padding begins, not halfway across.
    const edge = await page.evaluate(() => {
      const card = document.querySelector('.filters') as HTMLElement;
      const fields = document.querySelectorAll('app-audit-filter-form mat-form-field');
      const last = fields[fields.length - 1] as HTMLElement;
      const style = getComputedStyle(card);
      return (
        card.getBoundingClientRect().right -
        parseFloat(style.paddingRight) -
        last.getBoundingClientRect().right
      );
    });
    expect(Math.abs(edge)).toBeLessThanOrEqual(2);

    const chips = await page
      .locator('app-audit-table .dm-chip')
      .evaluateAll((els) => els.map((el) => el.getAttribute('data-tone')));
    expect(chips.length).toBeGreaterThan(0);
    expect(chips.every((tone) => ['ok', 'bad', 'warn'].includes(tone ?? ''))).toBe(true);
  });

  test('keeps the table inside its card and scrolls it there on a narrow screen', async ({
    page,
  }) => {
    await page.setViewportSize({ width: 600, height: 800 });
    await signIn(page, account('admin'));
    await page.goto('/admin/audit');
    await expect(page.locator('app-audit-table tbody tr').first()).toBeVisible();

    const fit = await page.evaluate(() => {
      const scroller = document.querySelector('app-audit-table .dm-table-scroll') as HTMLElement;
      return {
        page: document.documentElement.scrollWidth <= window.innerWidth,
        scrollsInside: scroller.scrollWidth > scroller.clientWidth,
      };
    });
    expect(fit).toEqual({ page: true, scrollsInside: true });
  });
});

test.describe('every palette', () => {
  test('keeps the new screens readable: no chip word is the colour of its own background', async ({
    page,
  }) => {
    await signIn(page, account('admin'));
    await page.goto('/admin/audit');
    await expect(page.locator('app-audit-table .dm-chip').first()).toBeVisible();

    for (const theme of ['Paper', 'Lilac', 'Night', 'Sage']) {
      await page.getByRole('button', { name: 'Account menu' }).click();
      await page.getByRole('menuitemradio', { name: theme }).click();
      const pairs = await page.locator('.dm-chip').evaluateAll((els) =>
        els.map((el) => ({
          text: getComputedStyle(el).color,
          card: getComputedStyle(el.closest('.dm-card') ?? document.body).backgroundColor,
        })),
      );
      expect(pairs.length, theme).toBeGreaterThan(0);
      for (const pair of pairs) {
        expect(pair.text, theme).not.toBe(pair.card);
      }
    }
  });
});
