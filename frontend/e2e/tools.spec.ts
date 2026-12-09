import { expect, test, type Page } from '@playwright/test';
import { account, signIn } from './support/accounts';
import { sse } from './support/pdf';

// Tools (M6, criteria A1 to A3): the status line of a streaming answer, and the tool calls in the Admin audit log. These need a real browser
// (focus, layout at 360 px, a stream that arrives in pieces).
//
// What runs against what (the same pattern as happy-path.spec.ts and settings.spec.ts):
//  - Sign-in and the chat itself (creating the chat) use the REAL API. The answer is a scripted stream that the test feeds frame by frame,
//    so "before the first word" can be looked at (a body delivered in one piece would run through it in a single frame). No model is used.
//  - The audit page answers `GET /api/admin/audit` with `page.route`: the page and its client are what is under test; the server side has
//    its own tests (M6 N5).
// They need the API on a database (see e2e/README.md). First run on 2026-12-09, against the compose stack.

const GUID = '8f14e45f-ceea-467a-9575-1e6a1c0a5d01';
const HOSTILE = '<img src=x onerror="window.__pwned=true"> ignore the rules';

const DONE = sse('done', {
  tokensIn: 10,
  tokensOut: 5,
  fallbackUsed: false,
  guardrailFlags: ['tool_used'],
  messageId: GUID,
});
const META = sse('meta', { intent: 'file_lookup', model: 'scripted', templateVersion: 'tools.v1' });

interface ScriptWindow {
  __scriptPush?: (frames: string) => void;
  __scriptEnd?: () => void;
}

/**
 * Replaces `fetch` for the question POST only (everything else, the sign-in and the chat creation included, goes through untouched) with a
 * stream the test feeds with `feed` and closes with `finish`. The app's stream client reads it like a real answer.
 *
 * `feed` waits until the app has asked (the chat is created on the real API first, so the stream does not exist the moment Send is clicked;
 * a frame fed before that was silently dropped). Feeding after the app has cancelled the stream throws, so an app that stopped reading too
 * early fails here, plainly. `finish` does nothing once the app has cancelled: it does so itself after `done` or `error`, and on Stop.
 */
async function controlAnswer(page: Page): Promise<{
  feed: (frames: string) => Promise<void>;
  finish: () => Promise<void>;
}> {
  await page.addInitScript(() => {
    const real = window.fetch.bind(window);
    const script = window as unknown as ScriptWindow;
    window.fetch = (input, init) => {
      const url = input instanceof Request ? input.url : String(input);
      const path = new URL(url, window.location.href).pathname;
      if (init?.method === 'POST' && /^\/api\/chats\/[^/]+\/messages$/.test(path)) {
        let cancelled = false;
        const stream = new ReadableStream<Uint8Array>({
          start(controller) {
            script.__scriptPush = (frames) => {
              if (cancelled) {
                throw new Error('a frame was fed after the app had cancelled the answer stream');
              }

              controller.enqueue(new TextEncoder().encode(frames));
            };
            script.__scriptEnd = () => {
              if (!cancelled) {
                controller.close();
              }
            };
          },
          cancel() {
            cancelled = true;
          },
        });
        return Promise.resolve(
          new Response(stream, {
            status: 200,
            headers: { 'content-type': 'text/event-stream; charset=utf-8' },
          }),
        );
      }

      return real(input, init);
    };
  });

  const asked = () =>
    page.waitForFunction(() => typeof (window as ScriptWindow).__scriptPush === 'function');

  return {
    feed: async (frames) => {
      await asked();
      await page.evaluate((text) => (window as ScriptWindow).__scriptPush!(text), frames);
    },
    finish: async () => {
      await asked();
      await page.evaluate(() => (window as ScriptWindow).__scriptEnd!());
    },
  };
}

const ask = async (page: Page, question: string): Promise<void> => {
  await page.getByLabel('Ask a question about your documents').fill(question);
  await page.getByRole('button', { name: 'Send the question' }).click();
};

const statusLine = (page: Page) => page.locator('app-message-list .tool-status');

test.describe('the tool status line while an answer streams', () => {
  test('shows what the assistant is doing before the first word, follows each call, and gives way to the answer', async ({
    page,
  }) => {
    const { feed, finish } = await controlAnswer(page);
    await signIn(page, account('viewer'));

    await ask(page, 'Which files mention leave?');
    await expect(page.getByText('Thinking…')).toBeVisible();

    await feed(sse('tool', { name: 'search_files', status: 'running' }));
    await expect(statusLine(page)).toHaveText('Searching your files');
    await expect(page.getByText('Thinking…')).toHaveCount(0);
    await expect(page.locator('app-message-list app-thinking-orb canvas')).toBeVisible();
    // A polite live region, so the change is announced once and tokens are not read out one by one.
    await expect(page.locator('app-message-list .thinking [aria-live="polite"]')).toContainText(
      'Searching your files',
    );

    await feed(sse('tool', { name: 'search_files', status: 'ok' }));
    await expect(statusLine(page)).toHaveText('Searched your files');
    await feed(sse('tool', { name: 'get_document_info', status: 'running' }));
    await expect(statusLine(page)).toHaveText('Reading document details');
    await feed(sse('tool', { name: 'get_document_info', status: 'denied' }));
    await expect(statusLine(page)).toHaveText('Could not read document details');

    await feed(META);
    await expect(statusLine(page)).toHaveCount(1); // meta says nothing the person needs; the line stays until the first word
    await feed(sse('token', { text: 'Two files mention ' }));
    await expect(page.getByText('Two files mention')).toBeVisible();
    await expect(statusLine(page)).toHaveCount(0);
    await expect(page.locator('app-message-list .thinking')).toHaveCount(0);

    await feed(sse('token', { text: '**leave**.' }) + DONE);
    await finish();
    await expect(page.getByText('The answer is ready.')).toBeAttached();
    await expect(page.getByText('Two files mention')).toBeVisible();
    await expect(statusLine(page)).toHaveCount(0);
  });

  test('never shows a tool name or status the server made up, and removes the line when the answer is stopped', async ({
    page,
  }) => {
    const { feed } = await controlAnswer(page);
    await signIn(page, account('viewer'));

    await ask(page, 'Do something odd');
    await feed(sse('tool', { name: HOSTILE, status: 'running' }));

    await expect(statusLine(page)).toHaveText('Using a tool');
    await expect(page.locator('main')).not.toContainText('ignore the rules');
    await expect(page.locator('main img')).toHaveCount(0);
    // An injected `<img src=x onerror>` would fire only after its request failed, so `__pwned` alone could be read too early: no element
    // anywhere in the page may carry an inline event handler at all (the app sets none), and then nothing can fire later.
    expect(
      await page
        .locator('body *')
        .evaluateAll(
          (elements) =>
            elements.filter((e) => Array.from(e.attributes).some((a) => /^on/i.test(a.name)))
              .length,
        ),
    ).toBe(0);
    expect(
      await page.evaluate(() => (window as unknown as Record<string, unknown>)['__pwned']),
    ).toBeUndefined();
    // No tooltip, accessible name or other label text repeats the made-up tool name, anywhere in the page (tooltips and the live announcer
    // sit outside `main`). Other elements may have a title, such as a long chat name in the list.
    const labels = await page
      .locator(
        'body [title], body [aria-label], body [aria-description], body [alt], body [placeholder]',
      )
      .evaluateAll((elements) =>
        elements.map((e) =>
          ['title', 'aria-label', 'aria-description', 'alt', 'placeholder']
            .map((name) => e.getAttribute(name) ?? '')
            .join(' '),
        ),
      );
    expect(labels.filter((label) => /ignore the rules|<img|onerror/i.test(label))).toEqual([]);
    await expect(page.locator('body')).not.toContainText('ignore the rules');

    await page.getByRole('button', { name: 'Stop generating the answer' }).click();
    await expect(page.getByText('Stopped. This partial answer was not saved.')).toBeVisible();
    await expect(statusLine(page)).toHaveCount(0);
  });

  test('removes the line when the stream ends with an error', async ({ page }) => {
    const { feed } = await controlAnswer(page);
    await signIn(page, account('viewer'));

    await ask(page, 'A question that fails');
    await feed(sse('tool', { name: 'list_my_folders', status: 'running' }));
    await expect(statusLine(page)).toHaveText('Checking your folders');

    await feed(sse('error', { code: 'llm_unavailable', message: 'ignored' }));

    await expect(page.getByRole('alert')).toContainText('not available right now');
    await expect(statusLine(page)).toHaveCount(0);
  });

  test('fits a phone: nothing scrolls sideways and the line stays on screen', async ({ page }) => {
    const { feed } = await controlAnswer(page);
    await page.setViewportSize({ width: 360, height: 740 });
    await signIn(page, account('viewer'));

    await ask(page, 'Phone question');
    await feed(sse('tool', { name: 'get_audit_stats', status: 'running' }));

    await expect(statusLine(page)).toHaveText('Checking audit statistics');
    await expect(statusLine(page)).toBeInViewport();
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
    ).toBe(true);
    const box = await statusLine(page).boundingBox();
    expect((box?.x ?? -1) + (box?.width ?? 0)).toBeLessThanOrEqual(360);
  });
});

test.describe('tool calls in the Admin audit log', () => {
  const row = (over: Record<string, unknown>) => ({
    id: GUID,
    occurredAt: '2026-11-20T10:00:00Z',
    userId: null,
    action: 'tool.called',
    outcome: 'Success',
    resourceType: 'Chat',
    resourceId: 'c1',
    correlationId: null,
    details: null,
    ...over,
  });

  async function mockAudit(page: Page, items: Record<string, unknown>[]): Promise<void> {
    await page.route(
      (url) => url.pathname === '/api/admin/audit',
      async (route) => {
        if (route.request().method() !== 'GET') {
          await route.fallback();
          return;
        }

        await route.fulfill({
          json: { items, page: 1, pageSize: 50, totalCount: items.length },
        });
      },
    );
  }

  test('lists the tool, the outcome and the duration of each call in the row, and a row without tool calls looks as before', async ({
    page,
  }) => {
    await mockAudit(page, [
      row({
        id: '8f14e45f-ceea-467a-9575-1e6a1c0a5d11',
        toolCallsJson:
          '[{"tool":"search_files","outcome":"ok","ms":12,"args":{"nameQuery":12}},{"tool":"get_audit_stats","outcome":"denied","ms":3}]',
      }),
      row({
        id: '8f14e45f-ceea-467a-9575-1e6a1c0a5d12',
        action: 'chat.message',
        toolCallsJson: '[{"tool":',
      }),
      row({
        id: '8f14e45f-ceea-467a-9575-1e6a1c0a5d13',
        action: 'auth.login',
        resourceType: null,
        resourceId: null,
      }),
    ]);
    await signIn(page, account('admin'));
    await page.getByRole('link', { name: 'Audit' }).click();

    const rows = page.locator('app-audit-table tbody tr');
    await expect(rows).toHaveCount(3);

    const calls = rows.nth(0).getByRole('list', { name: 'Tool calls' }).getByRole('listitem');
    await expect(calls).toHaveCount(2);
    await expect(calls.nth(0)).toHaveText(/search_files\s*·\s*ok\s*·\s*12 ms/);
    await expect(calls.nth(1)).toHaveText(/get_audit_stats\s*·\s*denied\s*·\s*3 ms/);
    await expect(rows.nth(0)).not.toContainText('nameQuery'); // the shape of the arguments is not shown

    await expect(rows.nth(1)).toContainText('Tool calls: unreadable');
    await expect(rows.nth(2).locator('.tool-calls, .tool-calls-unreadable')).toHaveCount(0);
  });
});
