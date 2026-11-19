import { expect, test, type Page } from '@playwright/test';
import { account, signIn } from './support/accounts';

// The look the owner asked for (ADR-016): the Agent Console template's sage palette, whatever the system is set to, a choice of the
// template's other palettes, and an animation when a tab is switched. These need a real browser: jsdom has no layout, no animations
// and no `color-scheme`.

const SAGE_SURFACE = 'rgb(192, 216, 200)'; // #c0d8c8, the template's
const NIGHT_SURFACE = 'rgb(23, 33, 27)'; // #17211b

const surface = (page: Page) =>
  page.evaluate(() => getComputedStyle(document.body).backgroundColor);

async function choose(page: Page, theme: string): Promise<void> {
  await page.getByRole('button', { name: 'Account menu' }).click();
  await page.getByRole('menuitemradio', { name: theme }).click();
}

/** Records where the pill is, and how opaque the page that was just routed in is, on every frame until `window.__stop()` is called. */
async function startSampling(page: Page): Promise<void> {
  await page.evaluate(() => {
    const samples: { pill: number | null; page: number | null }[] = [];
    let running = true;
    const tick = () => {
      const pill = document.querySelector('nav .pill');
      const routed = document.querySelector('app-shell main > :not(router-outlet)');
      samples.push({
        pill: pill ? pill.getBoundingClientRect().left : null,
        page: routed ? Number(getComputedStyle(routed).opacity) : null,
      });
      if (running) {
        requestAnimationFrame(tick);
      }
    };
    requestAnimationFrame(tick);
    (window as unknown as Record<string, unknown>)['__stop'] = () => {
      running = false;
      return samples;
    };
  });
}

async function stopSampling(page: Page) {
  return page.evaluate(() =>
    (
      window as unknown as { __stop: () => { pill: number | null; page: number | null }[] }
    ).__stop(),
  );
}

const pillLeft = (page: Page) =>
  page.evaluate(() => document.querySelector('nav .pill')?.getBoundingClientRect().left ?? null);
const tabLeft = (page: Page, name: string) =>
  page.getByRole('link', { name, exact: true }).evaluate((a) => a.getBoundingClientRect().left);

test.describe('the template palette', () => {
  test.use({ colorScheme: 'dark' }); // the owner's Windows is set to dark; the app used to follow it and never showed sage

  test('is sage even when the system is set to dark, and shows the sage surface on the chat screen', async ({
    page,
  }) => {
    await signIn(page, account('viewer'));

    await expect(page.getByRole('heading', { name: 'Ask about your documents' })).toBeVisible();
    expect(await surface(page)).toBe(SAGE_SURFACE);
    await expect(page.locator('html')).toHaveAttribute('data-dm-theme', 'sage');
  });

  test('the sign-in page is sage too, before anyone has signed in', async ({ page }) => {
    await page.goto('/login');

    await expect(page.getByRole('heading', { name: 'Welcome back' })).toBeVisible();
    expect(await surface(page)).toBe(SAGE_SURFACE);
  });

  test('can be changed in the account menu, is kept after a reload, and applies to the sign-in page', async ({
    page,
  }) => {
    await signIn(page, account('viewer'));

    await choose(page, 'Night');
    expect(await surface(page)).toBe(NIGHT_SURFACE);
    await expect(page.locator('html')).toHaveAttribute('data-dm-theme', 'night');

    await page.reload(); // the session is restored from the refresh cookie, the palette from the browser
    await expect(page.getByRole('heading', { name: 'Ask about your documents' })).toBeVisible();
    expect(await surface(page)).toBe(NIGHT_SURFACE);

    await page.getByRole('button', { name: 'Account menu' }).click();
    await expect(page.getByRole('menuitemradio', { name: 'Night' })).toHaveAttribute(
      'aria-checked',
      'true',
    );
    await page.keyboard.press('Escape');

    await choose(page, 'Sage');
    expect(await surface(page)).toBe(SAGE_SURFACE);
  });

  test('offers every palette of the template, each readable on the chat screen (no text colour is the surface colour)', async ({
    page,
  }) => {
    await signIn(page, account('viewer'));

    for (const theme of ['Paper', 'Lilac', 'Night', 'Sage']) {
      await choose(page, theme);
      const colours = await page.evaluate(() => {
        const heading = document.querySelector('h1.title, .welcome h1, h2');
        const style = getComputedStyle(document.body);
        return {
          surface: style.backgroundColor,
          ink: heading ? getComputedStyle(heading).color : style.color,
        };
      });
      expect(colours.ink, theme).not.toBe(colours.surface);
    }
  });
});

/** The radius of the reveal circle on the new page's snapshot, on every frame for `ms`; it is 0 when nothing is revealing. */
function sampleReveal(page: Page, ms: number): Promise<number[]> {
  return page.evaluate(
    (duration) =>
      new Promise<number[]>((resolve) => {
        const radii: number[] = [];
        const began = performance.now();
        const tick = () => {
          radii.push(
            parseFloat(
              getComputedStyle(
                document.documentElement,
                '::view-transition-new(root)',
              ).getPropertyValue('--dm-reveal-r'),
            ) || 0,
          );
          if (performance.now() - began < duration) {
            requestAnimationFrame(tick);
          } else {
            resolve(radii);
          }
        };
        requestAnimationFrame(tick);
      }),
    ms,
  );
}

test.describe('the day and night toggle', () => {
  test('switches to night through a growing circle, and back to sage the same way', async ({
    page,
  }) => {
    await signIn(page, account('viewer'));
    const toggle = page.getByRole('button', { name: 'Night mode' });
    await expect(toggle).toHaveAttribute('aria-pressed', 'false');

    const growing = sampleReveal(page, 1500);
    await toggle.click();
    const radii = await growing;

    expect(await surface(page)).toBe(NIGHT_SURFACE);
    await expect(toggle).toHaveAttribute('aria-pressed', 'true');
    const top = Math.max(...radii);
    expect(top).toBeGreaterThan(300); // grew across the window
    expect(radii.filter((r) => r > 20 && r < top - 20).length).toBeGreaterThan(5); // through many frames, not a jump
    expect(radii[radii.length - 1]).toBe(0); // and let go of afterwards

    await toggle.click();
    await expect.poll(() => surface(page)).toBe(SAGE_SURFACE);
    await expect(toggle).toHaveAttribute('aria-pressed', 'false');
  });

  test('is remembered after a reload', async ({ page }) => {
    await signIn(page, account('viewer'));
    await page.getByRole('button', { name: 'Night mode' }).click();
    await expect.poll(() => surface(page)).toBe(NIGHT_SURFACE);

    await page.reload();

    await expect(page.getByRole('button', { name: 'Night mode' })).toHaveAttribute(
      'aria-pressed',
      'true',
    );
    expect(await surface(page)).toBe(NIGHT_SURFACE);
  });

  test.describe('for a person who asked for less motion', () => {
    test.use({ reducedMotion: 'reduce' });

    test('changes at once, with no circle', async ({ page }) => {
      await signIn(page, account('viewer'));

      const growing = sampleReveal(page, 800);
      await page.getByRole('button', { name: 'Night mode' }).click();
      const radii = await growing;

      expect(await surface(page)).toBe(NIGHT_SURFACE);
      expect(Math.max(...radii)).toBe(0);
    });
  });
});

test.describe('the chat screen has edges you can see', () => {
  test('the chats column, the conversation and the question box are outlined, and the question box clearly', async ({
    page,
  }) => {
    await signIn(page, account('viewer'));
    await expect(page.getByLabel('Ask a question about your documents')).toBeVisible();

    const edges = await page.evaluate(() => {
      const edge = (selector: string) => {
        const el = document.querySelector(selector) as HTMLElement;
        const style = getComputedStyle(el);
        return {
          width: style.borderTopWidth,
          colour: style.borderTopColor,
          radius: style.borderTopLeftRadius,
          background: style.backgroundColor,
        };
      };
      return {
        side: edge('aside.side'),
        main: edge('section.main'),
        row: edge('app-composer .row'),
        page: getComputedStyle(document.body).backgroundColor,
      };
    });

    for (const panel of [edges.side, edges.main, edges.row]) {
      expect(panel.width).toBe('1px');
      expect(panel.colour).not.toBe('rgba(0, 0, 0, 0)');
      expect(panel.colour).not.toBe(edges.page); // an edge of the page's own colour would be no edge
      expect(parseFloat(panel.radius)).toBeGreaterThanOrEqual(12);
    }
    // The question box's border is the stronger one: darker than the panels' edges (on the sage page, a lower channel value).
    const channel = (colour: string) => {
      // `color-mix` comes back as color(srgb 0.3 0.4 0.3) (fractions); a plain colour as rgb(77, 102, 77).
      const [first] = colour.match(/[\d.]+/g) ?? ['NaN'];
      return colour.startsWith('color(') ? Number(first) * 255 : Number(first);
    };
    expect(channel(edges.row.colour)).toBeLessThan(channel(edges.main.colour));
  });
});

test.describe('switching tabs', () => {
  test('slides a pill from the old tab to the new one, and the new page settles in', async ({
    page,
  }) => {
    await signIn(page, account('viewer'));
    await expect(page.getByRole('link', { name: 'Chat', exact: true })).toHaveAttribute(
      'aria-current',
      'page',
    );
    await expect.poll(() => pillLeft(page)).not.toBeNull();
    const from = (await pillLeft(page)) as number;
    expect(from).toBeCloseTo(await tabLeft(page, 'Chat'), 0);

    await startSampling(page);
    await page.getByRole('link', { name: 'Folders', exact: true }).click();
    await expect(page.getByRole('heading', { name: 'Folders' })).toBeVisible();
    await page.waitForTimeout(900);
    const samples = await stopSampling(page);

    const to = await tabLeft(page, 'Folders');
    expect(to).toBeGreaterThan(from + 20);
    // It arrives...
    expect(await pillLeft(page)).toBeCloseTo(to, 0);
    // ...by passing through places in between (a jump would have no frame between the two).
    const lefts = samples.map((s) => s.pill).filter((left): left is number => left !== null);
    expect(lefts.some((left) => left > from + 5 && left < to - 5)).toBe(true);
    // The page that arrived was faded in: some frame had it partly transparent, and it ended fully opaque.
    const opacities = samples.map((s) => s.page).filter((o): o is number => o !== null);
    expect(opacities.filter((o) => o < 0.95).length).toBeGreaterThan(5); // a fade of about 25 frames, not a flash
    expect(opacities[opacities.length - 1]).toBe(1);
  });

  test('puts the pill in place on a first visit, with nothing sliding in from the corner', async ({
    page,
  }) => {
    await signIn(page, account('viewer'));
    await page.addInitScript(() => {
      const seen: number[] = [];
      (window as unknown as Record<string, unknown>)['__seen'] = seen;
      const tick = () => {
        const pill = document.querySelector('nav .pill');
        if (pill) {
          seen.push(pill.getBoundingClientRect().left);
        }
        requestAnimationFrame(tick);
      };
      requestAnimationFrame(tick);
    });

    await page.goto('/folders');
    await expect.poll(() => pillLeft(page)).not.toBeNull();
    await page.waitForTimeout(700);

    const seen = await page.evaluate(() => (window as unknown as { __seen: number[] }).__seen);
    const tab = await tabLeft(page, 'Folders');
    expect(seen.length).toBeGreaterThan(0);
    for (const left of seen) {
      expect(left).toBeCloseTo(tab, 0);
    }
  });

  test('hands the pill back when the page is not a tab, and the next tab takes it where it stands', async ({
    page,
  }) => {
    await signIn(page, account('viewer'));
    await expect.poll(() => pillLeft(page)).not.toBeNull();

    await page.goto('/admin/users'); // a Viewer is refused: the "not allowed" page is no tab
    await expect(page.locator('nav .pill')).toHaveCount(0);
    await expect(page.locator('nav a.active')).toHaveCount(0);

    await page.getByRole('link', { name: 'Folders', exact: true }).click();
    await expect.poll(() => pillLeft(page)).not.toBeNull();
    expect(await pillLeft(page)).toBeCloseTo(await tabLeft(page, 'Folders'), 0);
  });

  test('does not replay the page animation when another conversation is chosen inside the chat', async ({
    page,
  }) => {
    const chats = [1, 2].map((n) => ({
      id: `00000000-0000-4000-8000-00000000000${n}`,
      title: `Chat number ${n}`,
      createdAt: '2026-11-17T10:00:00Z',
      updatedAt: '2026-11-17T10:00:00Z',
    }));
    await page.route(
      (url) => url.pathname === '/api/chats',
      (route) =>
        route.request().method() === 'GET'
          ? route.fulfill({ json: { items: chats, page: 1, pageSize: 50, totalCount: 2 } })
          : route.fallback(),
    );
    await page.route('**/api/chats/*/messages', (route) =>
      route.request().method() === 'GET' ? route.fulfill({ json: [] }) : route.fallback(),
    );
    await signIn(page, account('viewer'));
    const list = page.getByRole('list', { name: 'Chats' });
    await expect(list.getByRole('listitem')).toHaveCount(2);
    await page.waitForTimeout(700); // the entrance has finished

    await page.evaluate(() => {
      document
        .querySelector('app-shell main > :not(router-outlet)')
        ?.setAttribute('data-probe', '1');
    });
    await list.getByRole('link', { name: 'Chat number 2' }).click();
    await page.waitForURL(/\/chat\/0000/);
    await page.waitForTimeout(300);

    // The same element is still there (a new one would have played its entrance again, and lost the probe).
    await expect(page.locator('app-shell main > [data-probe="1"]')).toHaveCount(1);
    const opacity = await page.evaluate(() =>
      Number(
        getComputedStyle(document.querySelector('app-shell main > :not(router-outlet)') as Element)
          .opacity,
      ),
    );
    expect(opacity).toBe(1);
  });

  test.describe('for a person who asked for less motion', () => {
    test.use({ reducedMotion: 'reduce' });

    test('the pill jumps and the page does not fade', async ({ page }) => {
      await signIn(page, account('viewer'));
      await expect.poll(() => pillLeft(page)).not.toBeNull();
      const from = (await pillLeft(page)) as number;

      await startSampling(page);
      await page.getByRole('link', { name: 'Folders', exact: true }).click();
      await expect(page.getByRole('heading', { name: 'Folders' })).toBeVisible();
      await page.waitForTimeout(500);
      const samples = await stopSampling(page);

      const to = await tabLeft(page, 'Folders');
      const lefts = samples.map((s) => s.pill).filter((left): left is number => left !== null);
      expect(lefts.some((left) => left > from + 5 && left < to - 5)).toBe(false);
      const opacities = samples.map((s) => s.page).filter((o): o is number => o !== null);
      // The 0.45 s fade is about 25 frames; "less motion" shortens it to a hundredth of a millisecond: one frame at most shows the start.
      expect(opacities.filter((o) => o < 0.95).length).toBeLessThanOrEqual(2);
    });
  });
});
