import { expect, test } from '@playwright/test';
import { account, signIn } from './support/accounts';

// The look of the Users page (ADR-016): cards with edges you can see, role pills, avatars, and entrances that run in order. These need a real
// browser: jsdom has no layout and no animations.

test.describe('the Users page', () => {
  test('is two cards with visible edges: the list and the new-user form, under a heading and role counts', async ({
    page,
  }) => {
    await signIn(page, account('admin'));
    await page.getByRole('link', { name: 'Users' }).click();
    await expect(page.getByRole('heading', { name: 'Users' })).toBeVisible();

    const cards = await page.locator('section.dm-card').evaluateAll((els) =>
      els.map((el) => {
        const style = getComputedStyle(el);
        return {
          width: style.borderTopWidth,
          colour: style.borderTopColor,
          radius: parseFloat(style.borderTopLeftRadius),
        };
      }),
    );
    expect(cards).toHaveLength(2);
    for (const card of cards) {
      expect(card.width).toBe('1px');
      expect(card.colour).not.toBe('rgba(0, 0, 0, 0)');
      expect(card.radius).toBeGreaterThanOrEqual(12);
    }
    await expect(page.getByRole('heading', { name: 'New user' })).toBeVisible();
    await expect(page.getByRole('group', { name: 'Accounts by role' })).toBeVisible();
    // The seeded accounts: at least one Admin, one Manager and one Viewer, each with a count.
    for (const label of ['Admins', 'Managers', 'Viewers']) {
      await expect(page.locator('.dm-stat', { hasText: label })).toBeVisible();
    }
  });

  test('shows each account with initials, and a role pill that is still a real, named select', async ({
    page,
  }) => {
    await signIn(page, account('admin'));
    await page.goto('/admin/users');
    const rows = page.locator('app-user-table tbody tr');
    await expect(rows.first()).toBeVisible();

    const first = await rows.first().evaluate((row) => {
      const avatar = row.querySelector('.dm-avatar') as HTMLElement;
      return {
        initials: avatar.getAttribute('data-initials'),
        painted: getComputedStyle(avatar, '::before').content,
        hidden: avatar.getAttribute('aria-hidden'),
        role: row.querySelector('.dm-pick')?.getAttribute('data-level'),
        select: row.querySelector('select')?.getAttribute('aria-label'),
      };
    });
    expect(first.initials).toMatch(/^\p{Lu}{1,2}$/u);
    expect(first.painted).toBe(`"${first.initials}"`);
    expect(first.hidden).toBe('true');
    expect(first.role).toMatch(/^(high|mid|low)$/);
    expect(first.select).toMatch(/^Role of /);
  });

  test('brings the rows in one after the other, and grows the bars', async ({ page }) => {
    await signIn(page, account('admin'));
    await page.goto('/admin/users');
    await expect(page.locator('app-user-table tbody tr').nth(2)).toBeVisible();

    const motion = await page.evaluate(() => ({
      rows: Array.from(document.querySelectorAll('app-user-table tbody tr'))
        .slice(0, 12)
        .map((row) => {
          const style = getComputedStyle(row);
          return { name: style.animationName, delay: parseFloat(style.animationDelay) };
        }),
      bar: getComputedStyle(document.querySelector('.dm-stat .dm-bar i') as Element).animationName,
    }));
    expect(motion.rows.length).toBeGreaterThanOrEqual(3);
    expect(motion.rows.every((row) => row.name === 'dm-row-in')).toBe(true);
    // Each row starts 45 ms after the one before it.
    const steps = motion.rows.slice(1).map((row, k) => row.delay - (motion.rows[k]?.delay ?? 0));
    expect(steps.length).toBeGreaterThanOrEqual(2);
    for (const step of steps) {
      expect(step).toBeCloseTo(0.045, 3);
    }
    expect(motion.bar).toBe('dm-grow');
  });

  test('shows the whole password hint: it grows its field instead of being cut off by the next one', async ({
    page,
  }) => {
    await signIn(page, account('admin'));
    await page.goto('/admin/users');
    const hint = page.locator('app-user-create-form mat-hint');
    await expect(hint).toBeVisible();

    const gap = await page.evaluate(() => {
      const hintBox = document
        .querySelector('app-user-create-form mat-hint')
        ?.getBoundingClientRect();
      const next = document
        .querySelectorAll('app-user-create-form mat-form-field')[3]
        ?.getBoundingClientRect();
      return hintBox && next ? next.top - hintBox.bottom : null;
    });
    expect(gap).not.toBeNull();
    expect(gap as number).toBeGreaterThanOrEqual(0); // the hint ends above the Role field, whatever the number of lines
  });

  test('fits a phone: nothing makes the page scroll sideways', async ({ page }) => {
    await page.setViewportSize({ width: 360, height: 740 });
    await signIn(page, account('admin'));
    await page.goto('/admin/users');
    await expect(page.getByRole('heading', { name: 'Users' })).toBeVisible();
    await page.waitForTimeout(900);

    expect(
      await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
    ).toBe(true);
    await expect(page.getByRole('button', { name: 'Create user' })).toBeVisible();
  });

  test('the role pills are readable in every palette (ink on the Admin pill, ink on the others)', async ({
    page,
  }) => {
    await signIn(page, account('admin'));
    await page.goto('/admin/users');
    await expect(page.locator('app-user-table tbody tr').first()).toBeVisible();

    for (const theme of ['Sage', 'Paper', 'Lilac', 'Night']) {
      await page.getByRole('button', { name: 'Account menu' }).click();
      await page.getByRole('menuitemradio', { name: theme }).click();
      const pills = await page.locator('.dm-pick select').evaluateAll((els) =>
        els.map((el) => {
          const style = getComputedStyle(el);
          return { text: style.color, background: style.backgroundColor };
        }),
      );
      for (const pill of pills) {
        expect(pill.text, theme).not.toBe(pill.background);
      }
    }
  });
});
