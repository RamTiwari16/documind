import { REVEAL_LAYER, REVEAL_MS, REVEAL_SOFT_PX, revealFrom } from './theme-reveal';

interface FakeTransition {
  ready: Promise<void>;
  finished: Promise<void>;
  finish(): void;
  fail(): void;
}

/** A `startViewTransition` that, like the browser, calls the update and hands back `ready` and `finished`. */
function fakeStart(calls: { update: () => void }[]) {
  const transitions: FakeTransition[] = [];
  const start = vi.fn((update: () => void) => {
    calls.push({ update });
    update();
    let finish: () => void = () => undefined;
    let fail: () => void = () => undefined;
    const transition: FakeTransition = {
      ready: Promise.resolve(),
      finished: new Promise<void>((resolve, reject) => {
        finish = resolve;
        fail = () => reject(new Error('skipped'));
      }),
      finish: () => finish(),
      fail: () => fail(),
    };
    transitions.push(transition);
    return transition;
  });
  return { start, transitions };
}

describe('revealFrom', () => {
  const root = document.documentElement;
  const animate = vi.fn();
  const cancel = vi.fn();

  beforeEach(() => {
    animate.mockReset().mockReturnValue({ cancel });
    cancel.mockReset();
    (root as unknown as { animate: unknown }).animate = animate;
    vi.stubGlobal('innerWidth', 1000);
    vi.stubGlobal('innerHeight', 600);
    vi.stubGlobal('matchMedia', () => ({ matches: false }));
  });

  afterEach(() => {
    delete (document as unknown as Record<string, unknown>)['startViewTransition'];
    delete (root as unknown as Record<string, unknown>)['animate'];
    vi.unstubAllGlobals();
    for (const name of ['--dm-reveal-x', '--dm-reveal-y', '--dm-reveal-soft']) {
      root.style.removeProperty(name);
    }
  });

  it('runs the update at once, and exactly once, where the browser has no view transitions', () => {
    const update = vi.fn();

    revealFrom(document, { x: 10, y: 10 }, update);

    expect(update).toHaveBeenCalledTimes(1);
    expect(animate).not.toHaveBeenCalled();
  });

  it('runs the update at once when there is no origin to grow from', () => {
    const { start } = fakeStart([]);
    (document as unknown as Record<string, unknown>)['startViewTransition'] = start;
    const update = vi.fn();

    revealFrom(document, null, update);

    expect(update).toHaveBeenCalledTimes(1);
    expect(start).not.toHaveBeenCalled();
  });

  it('does not animate for a person who asked for less motion', () => {
    vi.stubGlobal('matchMedia', (query: string) => ({ matches: query.includes('reduce') }));
    const { start } = fakeStart([]);
    (document as unknown as Record<string, unknown>)['startViewTransition'] = start;
    const update = vi.fn();

    revealFrom(document, { x: 10, y: 10 }, update);

    expect(update).toHaveBeenCalledTimes(1);
    expect(start).not.toHaveBeenCalled();
  });

  it('puts the change inside a view transition, centred on the origin, and grows the circle past the farthest corner and its blurred rim', async () => {
    const { start, transitions } = fakeStart([]);
    (document as unknown as Record<string, unknown>)['startViewTransition'] = start;
    const update = vi.fn();

    revealFrom(document, { x: 900, y: 40 }, update);
    await transitions[0].ready;
    await Promise.resolve();

    expect(update).toHaveBeenCalledTimes(1);
    expect(root.style.getPropertyValue('--dm-reveal-x')).toBe('900px');
    expect(root.style.getPropertyValue('--dm-reveal-y')).toBe('40px');
    expect(root.style.getPropertyValue('--dm-reveal-soft')).toBe(`${REVEAL_SOFT_PX}px`);
    // The farthest corner from (900, 40) in a 1000 x 600 window is the bottom left: 900 across, 560 down.
    const reach = Math.hypot(900, 560);
    expect(animate).toHaveBeenCalledTimes(1);
    const [frames, options] = animate.mock.calls[0];
    expect(frames['--dm-reveal-r'][0]).toBe('0px');
    expect(frames['--dm-reveal-r'][1]).toBe(`${Math.ceil(reach + REVEAL_SOFT_PX)}px`);
    expect(options.duration).toBe(REVEAL_MS);
    expect(options.fill).toBe('forwards'); // it must not snap back before the transition ends
    // On the new page's snapshot, not on the document: only an animation on a layer of the transition keeps the transition alive.
    expect(options.pseudoElement).toBe('::view-transition-new(root)');
    expect(options.pseudoElement).toBe(REVEAL_LAYER);
  });

  it('clears what it set, and lets the animation go, when the transition is over', async () => {
    const { start, transitions } = fakeStart([]);
    (document as unknown as Record<string, unknown>)['startViewTransition'] = start;
    revealFrom(document, { x: 5, y: 5 }, vi.fn());
    await transitions[0].ready;
    await Promise.resolve();

    transitions[0].finish();
    await transitions[0].finished;
    await Promise.resolve();

    expect(root.style.getPropertyValue('--dm-reveal-x')).toBe('');
    expect(root.style.getPropertyValue('--dm-reveal-soft')).toBe('');
    expect(cancel).toHaveBeenCalled();
  });

  it('still clears when the transition is skipped or fails, and never throws', async () => {
    const { start, transitions } = fakeStart([]);
    (document as unknown as Record<string, unknown>)['startViewTransition'] = start;
    revealFrom(document, { x: 5, y: 5 }, vi.fn());
    await transitions[0].ready;

    transitions[0].fail();
    await transitions[0].finished.catch(() => undefined);
    await Promise.resolve();

    expect(root.style.getPropertyValue('--dm-reveal-x')).toBe('');
  });

  it('a second press does not have its circle cleared by the end of the first', async () => {
    const { start, transitions } = fakeStart([]);
    (document as unknown as Record<string, unknown>)['startViewTransition'] = start;

    revealFrom(document, { x: 5, y: 5 }, vi.fn());
    await transitions[0].ready;
    await Promise.resolve(); // the first circle is growing
    revealFrom(document, { x: 500, y: 300 }, vi.fn());
    await transitions[1].ready;
    await Promise.resolve();

    transitions[0].finish(); // the first one, skipped by the second, ends
    await transitions[0].finished;
    await Promise.resolve();

    expect(root.style.getPropertyValue('--dm-reveal-x')).toBe('500px'); // the second is still using it
    expect(animate).toHaveBeenCalledTimes(2);
    expect(cancel).toHaveBeenCalledTimes(1); // only the first animation was let go, when the second began
  });

  it('a press made before the first circle is ready starts only one animation', async () => {
    const { start, transitions } = fakeStart([]);
    (document as unknown as Record<string, unknown>)['startViewTransition'] = start;

    revealFrom(document, { x: 5, y: 5 }, vi.fn());
    revealFrom(document, { x: 500, y: 300 }, vi.fn());
    await transitions[0].ready;
    await transitions[1].ready;
    await Promise.resolve();

    expect(animate).toHaveBeenCalledTimes(1);
  });

  it('makes the change here when the browser refuses to start the transition', () => {
    (document as unknown as Record<string, unknown>)['startViewTransition'] = () => {
      throw new Error('not allowed now');
    };
    const update = vi.fn();

    revealFrom(document, { x: 5, y: 5 }, update);

    expect(update).toHaveBeenCalledTimes(1);
  });
});
