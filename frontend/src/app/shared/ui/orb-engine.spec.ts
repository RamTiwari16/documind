import { OglApi, OrbEngine, OrbOptions, createOrbEngineWith } from './orb-engine';

// The real engine, driven with stand-ins for ogl and for the GPU (WebGL does not exist in the unit-test DOM): what these tests pin is the
// engine's own lifecycle, which is what ends in the plain fallback disc when something goes wrong.

interface FakeUniform {
  value: number | { x: number; y: number; z: number };
}

class FakeGl {
  lost = 0;
  constructor(
    readonly canvas: HTMLCanvasElement,
    private readonly linked: boolean,
  ) {}
  readonly LINK_STATUS = 35714;
  clearColor(): void {
    // the stand-in has nothing to clear
  }
  getProgramParameter(): boolean {
    return this.linked;
  }
  getExtension(name: string): { loseContext(): void } | null {
    return name === 'WEBGL_lose_context' ? { loseContext: () => this.lost++ } : null;
  }
}

function fakeOgl(linked = true) {
  const world = {
    renderers: [] as FakeRenderer[],
    programs: [] as FakeProgram[],
    geometries: [] as FakeGeometry[],
  };

  class FakeRenderer {
    dpr: number;
    width = 0;
    height = 0;
    rendered = 0;
    sizes: [number, number][] = [];
    readonly gl: FakeGl;
    constructor(readonly options: { canvas: HTMLCanvasElement; dpr: number; webgl: number }) {
      this.dpr = options.dpr;
      this.gl = new FakeGl(options.canvas, linked);
      world.renderers.push(this);
    }
    setSize(width: number, height: number): void {
      this.sizes.push([width, height]);
      this.options.canvas.width = width * this.dpr;
      this.options.canvas.height = height * this.dpr;
    }
    render(): void {
      this.rendered++;
    }
  }

  class FakeProgram {
    readonly program = {};
    readonly uniforms: Record<string, FakeUniform>;
    removed = 0;
    constructor(_gl: unknown, options: { uniforms: Record<string, FakeUniform> }) {
      this.uniforms = options.uniforms;
      world.programs.push(this);
    }
    remove(): void {
      this.removed++;
    }
  }

  class FakeGeometry {
    removed = 0;
    constructor() {
      world.geometries.push(this);
    }
    remove(): void {
      this.removed++;
    }
  }

  class FakeVec3 {
    constructor(
      public x = 0,
      public y = 0,
      public z = 0,
    ) {}
    set(x: number, y: number, z: number): this {
      this.x = x;
      this.y = y;
      this.z = z;
      return this;
    }
  }

  class FakeMesh {}

  const ogl = {
    Renderer: FakeRenderer,
    Program: FakeProgram,
    Triangle: FakeGeometry,
    Mesh: FakeMesh,
    Vec3: FakeVec3,
  } as unknown as OglApi;
  return { world, ogl };
}

// ---------------------------------------------------------------------------------------------------------------- the browser

let frames: Map<number, (now: number) => void>;
let nextFrame: number;
let cancelled: number;
let observers: { callback: () => void; observed: number; disconnected: number }[];

/** Runs the callbacks queued at this moment (each one queues itself again, as the engine's frame does). */
const tick = (now: number): void => {
  const due = [...frames.values()];
  frames.clear();
  due.forEach((callback) => callback(now));
};

function host(width = 200, height = 100): HTMLElement {
  const element = document.createElement('div');
  size(element, width, height);
  return element;
}

function size(element: HTMLElement, width: number, height: number): void {
  Object.defineProperty(element, 'clientWidth', { value: width, configurable: true });
  Object.defineProperty(element, 'clientHeight', { value: height, configurable: true });
}

const canvasOf = (element: HTMLElement) => element.querySelector('canvas') as HTMLCanvasElement;
const options: OrbOptions = { intensity: 0, animate: true };

async function start(
  over: Partial<OrbOptions> = {},
  config: { linked?: boolean; element?: HTMLElement; onLost?: () => void } = {},
) {
  const { world, ogl } = fakeOgl(config.linked ?? true);
  const element = config.element ?? host();
  const onLost = config.onLost ?? (() => undefined);
  const engine = await createOrbEngineWith(ogl)(element, { ...options, ...over }, onLost);
  return { world, engine, element, uniform: (name: string) => world.programs[0].uniforms[name] };
}

beforeEach(() => {
  frames = new Map();
  nextFrame = 1;
  cancelled = 0;
  observers = [];
  vi.stubGlobal('WebGLRenderingContext', class {});
  vi.stubGlobal('devicePixelRatio', 2);
  vi.stubGlobal('requestAnimationFrame', (callback: (now: number) => void) => {
    frames.set(nextFrame, callback);
    return nextFrame++;
  });
  vi.stubGlobal('cancelAnimationFrame', (id: number) => {
    cancelled++;
    frames.delete(id);
  });
  vi.stubGlobal(
    'ResizeObserver',
    class {
      private readonly record: { callback: () => void; observed: number; disconnected: number } = {
        callback: () => undefined,
        observed: 0,
        disconnected: 0,
      };
      constructor(callback: () => void) {
        this.record.callback = callback;
        observers.push(this.record);
      }
      observe(): void {
        this.record.observed++;
      }
      disconnect(): void {
        this.record.disconnected++;
      }
    },
  );
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockImplementation(() => ({}) as never);
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('the orb engine', () => {
  it('draws into a canvas in the host, sized to the host and the pixel ratio, and keeps drawing frames', async () => {
    const { world, element, uniform } = await start();
    const renderer = world.renderers[0];

    expect(canvasOf(element)).not.toBeNull();
    expect(renderer.sizes).toEqual([[200, 100]]); // ogl multiplies by its own pixel ratio
    expect(canvasOf(element).width).toBe(400);
    expect(uniform('iResolution').value).toMatchObject({ x: 400, y: 200, z: 2 });
    expect(renderer.rendered).toBe(1); // a frame at once, not a blank canvas until the first animation frame

    tick(1000);
    expect(renderer.rendered).toBe(2);
    expect(frames.size).toBe(1); // and it asked for the next
  });

  it('uses WebGL 1 when the browser refuses WebGL 2, and caps the pixel ratio at 2', async () => {
    vi.stubGlobal('devicePixelRatio', 3);
    const getContext = vi
      .spyOn(HTMLCanvasElement.prototype, 'getContext')
      .mockImplementation(((type: string) => (type === 'webgl2' ? null : {})) as never);

    const { world } = await start();

    expect(getContext).toHaveBeenCalledWith('webgl2', expect.anything());
    expect(world.renderers[0].options.webgl).toBe(1);
    expect(world.renderers[0].options.dpr).toBe(2);
  });

  it('draws at most 30 frames a second, however often the browser asks', async () => {
    const { world } = await start();
    const renderer = world.renderers[0];
    tick(1000);
    const after = renderer.rendered;

    tick(1010); // 10 ms later: too soon
    expect(renderer.rendered).toBe(after);
    tick(1040); // 40 ms after the last drawn frame
    expect(renderer.rendered).toBe(after + 1);
  });

  it('keeps about 30 frames a second on a 60 Hz screen, not 20 (timestamps are a hair short of an exact 33.3 ms)', async () => {
    const { world } = await start();
    const renderer = world.renderers[0];
    tick(1000);
    const before = renderer.rendered;

    for (let n = 1; n <= 60; n++) {
      tick(1000 + n * 16.6); // one second of a 60 Hz screen; two frames read 33.2 apart, a hair short of 33.3
    }

    const drawn = renderer.rendered - before;
    expect(drawn).toBeGreaterThanOrEqual(29);
    expect(drawn).toBeLessThanOrEqual(31);
  });

  it('is still at rest, and turns and wobbles when it is asked to think (eased in, not a jump)', async () => {
    const { engine, uniform } = await start();
    tick(1000);
    tick(1040);
    expect(uniform('hover').value).toBe(0);
    expect(uniform('rot').value).toBe(0);

    engine?.setIntensity(1);
    for (let now = 1080; now <= 1480; now += 40) {
      tick(now);
    }
    expect(uniform('hover').value).toBeGreaterThan(0.5);
    expect(uniform('hover').value).toBeLessThan(1); // eased, still on its way
    expect(uniform('hoverIntensity').value).toBeGreaterThan(0);
    expect(uniform('rot').value).toBeGreaterThan(0);
  });

  it('clamps the intensity it is given to 0..1', async () => {
    const { engine, uniform } = await start();
    tick(1000);
    engine?.setIntensity(50);
    for (let now = 1040; now <= 6000; now += 40) {
      tick(now);
    }

    expect(uniform('hover').value).toBeLessThanOrEqual(1);
  });

  it('draws one still frame when told to stop animating, and starts again when told to animate', async () => {
    const { world, engine, uniform } = await start({ intensity: 1 });
    const renderer = world.renderers[0];
    for (let now = 1000; now <= 1400; now += 40) {
      tick(now);
    }
    const drawn = renderer.rendered;
    expect(uniform('rot').value).toBeGreaterThan(0);

    (engine as OrbEngine).setAnimate(false);
    expect(frames.size).toBe(0); // the loop stopped
    expect(renderer.rendered).toBe(drawn + 1); // one still frame
    expect(uniform('iTime').value).toBe(3);
    expect(uniform('rot').value).toBe(0);
    expect(uniform('hover').value).toBe(0);

    (engine as OrbEngine).setAnimate(true);
    expect(frames.size).toBe(1);
  });

  it('never schedules a frame when it starts still (reduced motion), and ignores the intensity then', async () => {
    const { world, engine } = await start({ animate: false });
    const renderer = world.renderers[0];
    expect(frames.size).toBe(0);
    const drawn = renderer.rendered;
    expect(drawn).toBeGreaterThan(0); // the still frame

    engine?.setIntensity(1);

    expect(renderer.rendered).toBe(drawn);
    expect(frames.size).toBe(0);
  });

  it('draws again at once after a resize (resizing clears the canvas), follows the pixel ratio, and ignores a host with no size', async () => {
    const { world, element, uniform } = await start();
    const renderer = world.renderers[0];
    const observer = observers[0];
    expect(observer.observed).toBe(1);
    const drawn = renderer.rendered;

    vi.stubGlobal('devicePixelRatio', 1);
    size(element, 300, 150);
    observer.callback();
    expect(renderer.sizes.at(-1)).toEqual([300, 150]);
    expect(renderer.dpr).toBe(1);
    expect(uniform('iResolution').value).toMatchObject({ x: 300, y: 150, z: 2 });
    expect(renderer.rendered).toBe(drawn + 1);

    size(element, 0, 0); // a hidden host
    observer.callback();
    expect(renderer.sizes).toHaveLength(2);
    expect(renderer.rendered).toBe(drawn + 1);
  });

  it('gives nothing, and lets the GPU go, when the shader does not link (so the page shows its fallback)', async () => {
    const { world, engine, element } = await start({}, { linked: false });

    expect(engine).toBeNull();
    expect(world.programs[0].removed).toBe(1);
    expect(world.geometries[0].removed).toBe(1);
    expect(world.renderers[0].gl.lost).toBe(1);
    expect(element.children).toHaveLength(0);
    expect(frames.size).toBe(0);
  });

  it('stops, and says so once, when the GPU takes the context away', async () => {
    const onLost = vi.fn();
    const { world, element } = await start({}, { onLost });
    const renderer = world.renderers[0];
    tick(1000);
    const drawn = renderer.rendered;

    const event = new Event('webglcontextlost', { cancelable: true });
    canvasOf(element).dispatchEvent(event);

    expect(event.defaultPrevented).toBe(true); // otherwise the browser would never be able to restore it
    expect(onLost).toHaveBeenCalledTimes(1);
    expect(frames.size).toBe(0);
    tick(2000);
    expect(renderer.rendered).toBe(drawn);
  });

  it('cleans up completely, and a second destroy is harmless', async () => {
    const { world, engine, element } = await start();
    const renderer = world.renderers[0];

    engine?.destroy();
    engine?.destroy();

    expect(canvasOf(element)).toBeNull();
    expect(frames.size).toBe(0);
    expect(observers[0].disconnected).toBe(1);
    expect(world.programs[0].removed).toBe(1);
    expect(world.geometries[0].removed).toBe(1);
    expect(renderer.gl.lost).toBe(1);

    const sizes = renderer.sizes.length;
    observers[0].callback(); // a resize that was already on its way
    expect(renderer.sizes).toHaveLength(sizes);
    expect(cancelled).toBeGreaterThan(0);
  });
});
