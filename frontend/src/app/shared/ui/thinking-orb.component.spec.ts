import { Component, signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import type { OrbEngine, OrbEngineFactory, OrbOptions } from './orb-engine';
import { ORB_ENGINE, ThinkingOrbComponent } from './thinking-orb.component';

class FakeEngine implements OrbEngine {
  readonly intensities: number[] = [];
  readonly animations: boolean[] = [];
  destroyed = 0;
  setIntensity(value: number): void {
    this.intensities.push(value);
  }
  setAnimate(animate: boolean): void {
    this.animations.push(animate);
  }
  destroy(): void {
    this.destroyed++;
  }
}

interface Call {
  readonly host: HTMLElement;
  readonly options: OrbOptions;
  readonly onLost: () => void;
}

/** A factory that records how it was called and answers with whatever the test hands it. */
function fakeFactory(answer: () => Promise<OrbEngine | null>) {
  const calls: Call[] = [];
  const factory: OrbEngineFactory = (host, options, onLost) => {
    calls.push({ host, options, onLost });
    return answer();
  };
  return { calls, factory };
}

@Component({
  imports: [ThinkingOrbComponent],
  template: `@if (shown()) {
    <app-thinking-orb [active]="active()" />
  }`,
})
class Host {
  readonly shown = signal(true);
  readonly active = signal(false);
}

async function render(factory: OrbEngineFactory | null, initial: { active?: boolean } = {}) {
  TestBed.configureTestingModule({
    providers: factory === null ? [] : [{ provide: ORB_ENGINE, useValue: factory }],
  });
  const fixture = TestBed.createComponent(Host);
  fixture.componentInstance.active.set(initial.active ?? false);
  await fixture.whenStable();
  return { fixture, host: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
}

async function settle(fixture: ComponentFixture<unknown>): Promise<void> {
  await fixture.whenStable();
  fixture.detectChanges();
}

const fallback = (root: HTMLElement) => root.querySelector('.fallback');

/** A controllable `matchMedia`: one query whose answer the test can change. */
function stubMotion(reduced: boolean) {
  const listeners = new Set<() => void>();
  const query = {
    matches: reduced,
    addEventListener: (_: string, listener: () => void) => listeners.add(listener),
    removeEventListener: (_: string, listener: () => void) => listeners.delete(listener),
  };
  vi.stubGlobal('matchMedia', () => query);
  return {
    listeners,
    change(next: boolean) {
      query.matches = next;
      listeners.forEach((listener) => listener());
    },
  };
}

describe('ThinkingOrbComponent', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it('starts the engine with the options it was given, in the stage element, and drops the fallback once it is live', async () => {
    const engine = new FakeEngine();
    const { calls, factory } = fakeFactory(() => Promise.resolve(engine));
    const { fixture, root } = await render(factory, { active: true });

    await vi.waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].host.classList.contains('stage')).toBe(true);
    expect(calls[0].options).toEqual({ intensity: 1, animate: true });
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(fallback(root)).toBeNull();
    });
  });

  it('passes a change of `active` on as intensity 1 or 0', async () => {
    const engine = new FakeEngine();
    const { factory } = fakeFactory(() => Promise.resolve(engine));
    const { fixture, host, root } = await render(factory);
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(fallback(root)).toBeNull();
    });

    host.active.set(true);
    await settle(fixture);
    expect(engine.intensities.at(-1)).toBe(1);

    host.active.set(false);
    await settle(fixture);
    expect(engine.intensities.at(-1)).toBe(0);
  });

  it('shows the plain disc when this browser has no WebGL, and the disc speeds up while active', async () => {
    const { factory } = fakeFactory(() => Promise.resolve(null));
    const { fixture, host, root } = await render(factory);
    await settle(fixture);

    expect(fallback(root)).not.toBeNull();
    expect(root.querySelector('canvas')).toBeNull();
    expect(fallback(root)?.classList.contains('thinking')).toBe(false);

    host.active.set(true);
    await settle(fixture);
    expect(fallback(root)?.classList.contains('thinking')).toBe(true);
  });

  it('keeps the plain disc when the engine cannot be loaded or throws (a chunk that did not download)', async () => {
    const { factory } = fakeFactory(() => Promise.reject(new Error('Loading chunk failed')));
    const { fixture, root } = await render(factory);
    await settle(fixture);
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();

    expect(fallback(root)).not.toBeNull();
  });

  it('ends the engine when the component goes away', async () => {
    const engine = new FakeEngine();
    const { factory } = fakeFactory(() => Promise.resolve(engine));
    const { fixture, host, root } = await render(factory);
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(fallback(root)).toBeNull();
    });

    host.shown.set(false);
    await settle(fixture);

    expect(engine.destroyed).toBe(1);
  });

  it('brings an engine that arrives late up to date with an input that changed while it was loading', async () => {
    const engine = new FakeEngine();
    let arrive: (engine: OrbEngine) => void = () => undefined;
    const { factory } = fakeFactory(() => new Promise<OrbEngine>((resolve) => (arrive = resolve)));
    const { fixture, host, root } = await render(factory);

    host.active.set(true); // a sign-in started before the chunk had downloaded
    await settle(fixture);
    arrive(engine);

    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(fallback(root)).toBeNull();
    });
    expect(engine.intensities.at(-1)).toBe(1);
  });

  it('ends an engine that arrives after the component has already gone (no canvas left running)', async () => {
    const engine = new FakeEngine();
    let arrive: (engine: OrbEngine) => void = () => undefined;
    const { factory } = fakeFactory(() => new Promise<OrbEngine>((resolve) => (arrive = resolve)));
    const { fixture, host } = await render(factory);

    host.shown.set(false);
    await settle(fixture);
    arrive(engine);
    await vi.waitFor(() => expect(engine.destroyed).toBe(1));
  });

  it('goes back to the plain disc, and ends the engine, when the GPU takes the context away', async () => {
    const engine = new FakeEngine();
    const { calls, factory } = fakeFactory(() => Promise.resolve(engine));
    const { fixture, root } = await render(factory);
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(fallback(root)).toBeNull();
    });

    calls[0].onLost();
    await settle(fixture);

    expect(engine.destroyed).toBe(1);
    expect(fallback(root)).not.toBeNull();
  });

  it('asks for one still frame when the person prefers reduced motion, and follows a change of that setting', async () => {
    const motion = stubMotion(true);
    const engine = new FakeEngine();
    const { calls, factory } = fakeFactory(() => Promise.resolve(engine));
    const { fixture, root } = await render(factory);
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(fallback(root)).toBeNull();
    });

    expect(calls[0].options.animate).toBe(false);
    motion.change(false);
    expect(engine.animations).toEqual([true]);

    fixture.destroy();
    expect(motion.listeners.size).toBe(0); // the listener goes with the component
  });

  it('is decorative: hidden from screen readers', async () => {
    const { factory } = fakeFactory(() => Promise.resolve(null));
    const { root } = await render(factory);

    expect(root.querySelector('app-thinking-orb')?.getAttribute('aria-hidden')).toBe('true');
  });
});

describe('the default orb engine', () => {
  afterEach(() => vi.unstubAllGlobals());

  const options: OrbOptions = { intensity: 0, animate: true };

  it('gives nothing, quietly, where there is no WebGL at all (the unit-test DOM, an old browser)', async () => {
    const error = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    TestBed.configureTestingModule({});
    const host = document.createElement('div');

    await expect(TestBed.inject(ORB_ENGINE)(host, options, () => undefined)).resolves.toBeNull();

    expect(host.children).toHaveLength(0);
    expect(error).not.toHaveBeenCalled(); // ogl itself would log, then throw, if it were asked for a context that does not exist
  });

  it('gives nothing when WebGL exists but the browser refuses a context (a blocked GPU)', async () => {
    vi.stubGlobal('WebGLRenderingContext', class {});
    const getContext = vi
      .spyOn(HTMLCanvasElement.prototype, 'getContext')
      .mockImplementation(() => null);
    TestBed.configureTestingModule({});
    const host = document.createElement('div');

    await expect(TestBed.inject(ORB_ENGINE)(host, options, () => undefined)).resolves.toBeNull();

    expect(getContext).toHaveBeenCalledWith('webgl2', expect.objectContaining({ alpha: true }));
    expect(getContext).toHaveBeenCalledWith('webgl', expect.objectContaining({ alpha: true }));
    expect(host.children).toHaveLength(0);
    getContext.mockRestore();
  });
});
