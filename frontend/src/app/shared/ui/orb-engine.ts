import { Mesh, Program, Renderer, Triangle, Vec3 } from 'ogl';

/** What the orb component needs of the WebGL part; the component never touches WebGL itself, so it can be tested without it. */
export interface OrbOptions {
  /** 0 = resting, 1 = thinking. */
  readonly intensity: number;
  /** false draws one still frame (a person who asked for reduced motion). */
  readonly animate: boolean;
}

export interface OrbEngine {
  setIntensity(value: number): void;
  setAnimate(animate: boolean): void;
  destroy(): void;
}

/** Returns null when this browser cannot give WebGL, and calls `onLost` if the GPU takes the context away later. */
export type OrbEngineFactory = (
  host: HTMLElement,
  options: OrbOptions,
  onLost: () => void,
) => Promise<OrbEngine | null>;

// Time runs at 1x at rest and faster while thinking; the picture turns and wobbles only then.
const THINKING_TIME_BOOST = 1.4;
const THINKING_TURN_RATE = 1.6;
const THINKING_WOBBLE = 0.8;
/** The frame drawn when motion is off: a pleasant moment of the swirl, not the empty first frame. */
const STILL_TIME = 3;
const MAX_DPR = 2;
/**
 * At most this many frames a second. The swirl is slow, and a browser that draws WebGL in software (a virtual machine, a remote desktop, a
 * blocked GPU) would otherwise redraw a noise shader on every screen refresh for as long as the orb is shown.
 */
// Two milliseconds short of 33.3: animation-frame timestamps are quantised, so on a 60, 120 or 144 Hz screen two frames can read 33.2 apart.
const MIN_FRAME_MS = 1000 / 30 - 2;

// One set of attributes for the probe and for ogl, so the context that is created is the one that is used (a canvas keeps its first).
const CONTEXT_ATTRIBUTES: WebGLContextAttributes = {
  alpha: true,
  antialias: true,
  depth: false,
  stencil: false,
  // The shader writes premultiplied colour (rgb * a), so the canvas must be composited as premultiplied.
  premultipliedAlpha: true,
  preserveDrawingBuffer: false,
  powerPreference: 'default',
};

const VERTEX = /* glsl */ `
  precision highp float;
  attribute vec2 position;
  attribute vec2 uv;
  varying vec2 vUv;
  void main() {
    vUv = uv;
    gl_Position = vec4(position, 0.0, 1.0);
  }
`;

// The swirl: simplex noise bending a glowing ring, a light that circles it, and a hue rotation done in YIQ space.
// Adapted from the "voice powered orb" component the owner supplied (which itself descends from the React Bits Orb).
const FRAGMENT = /* glsl */ `
  precision highp float;

  uniform float iTime;
  uniform vec3 iResolution;
  uniform float hue;
  uniform float hover;
  uniform float rot;
  uniform float hoverIntensity;
  varying vec2 vUv;

  vec3 rgb2yiq(vec3 c) {
    float y = dot(c, vec3(0.299, 0.587, 0.114));
    float i = dot(c, vec3(0.596, -0.274, -0.322));
    float q = dot(c, vec3(0.211, -0.523, 0.312));
    return vec3(y, i, q);
  }

  vec3 yiq2rgb(vec3 c) {
    float r = c.x + 0.956 * c.y + 0.621 * c.z;
    float g = c.x - 0.272 * c.y - 0.647 * c.z;
    float b = c.x - 1.106 * c.y + 1.703 * c.z;
    return vec3(r, g, b);
  }

  vec3 adjustHue(vec3 color, float hueDeg) {
    float hueRad = hueDeg * 3.14159265 / 180.0;
    vec3 yiq = rgb2yiq(color);
    float cosA = cos(hueRad);
    float sinA = sin(hueRad);
    float i = yiq.y * cosA - yiq.z * sinA;
    float q = yiq.y * sinA + yiq.z * cosA;
    yiq.y = i;
    yiq.z = q;
    return yiq2rgb(yiq);
  }

  vec3 hash33(vec3 p3) {
    p3 = fract(p3 * vec3(0.1031, 0.11369, 0.13787));
    p3 += dot(p3, p3.yxz + 19.19);
    return -1.0 + 2.0 * fract(vec3(
      p3.x + p3.y,
      p3.x + p3.z,
      p3.y + p3.z
    ) * p3.zyx);
  }

  float snoise3(vec3 p) {
    const float K1 = 0.333333333;
    const float K2 = 0.166666667;
    vec3 i = floor(p + (p.x + p.y + p.z) * K1);
    vec3 d0 = p - (i - (i.x + i.y + i.z) * K2);
    vec3 e = step(vec3(0.0), d0 - d0.yzx);
    vec3 i1 = e * (1.0 - e.zxy);
    vec3 i2 = 1.0 - e.zxy * (1.0 - e);
    vec3 d1 = d0 - (i1 - K2);
    vec3 d2 = d0 - (i2 - K1);
    vec3 d3 = d0 - 0.5;
    vec4 h = max(0.6 - vec4(
      dot(d0, d0),
      dot(d1, d1),
      dot(d2, d2),
      dot(d3, d3)
    ), 0.0);
    vec4 n = h * h * h * h * vec4(
      dot(d0, hash33(i)),
      dot(d1, hash33(i + i1)),
      dot(d2, hash33(i + i2)),
      dot(d3, hash33(i + 1.0))
    );
    return dot(vec4(31.316), n);
  }

  vec4 extractAlpha(vec3 colorIn) {
    float a = max(max(colorIn.r, colorIn.g), colorIn.b);
    return vec4(colorIn.rgb / (a + 1e-5), a);
  }

  const vec3 baseColor1 = vec3(0.611765, 0.262745, 0.996078);
  const vec3 baseColor2 = vec3(0.298039, 0.760784, 0.913725);
  const vec3 baseColor3 = vec3(0.062745, 0.078431, 0.600000);
  const float innerRadius = 0.6;
  const float noiseScale = 0.65;

  float light1(float intensity, float attenuation, float dist) {
    return intensity / (1.0 + dist * attenuation);
  }

  float light2(float intensity, float attenuation, float dist) {
    return intensity / (1.0 + dist * dist * attenuation);
  }

  vec4 draw(vec2 uv) {
    vec3 color1 = adjustHue(baseColor1, hue);
    vec3 color2 = adjustHue(baseColor2, hue);
    vec3 color3 = adjustHue(baseColor3, hue);

    float ang = atan(uv.y, uv.x);
    float len = length(uv);
    float invLen = len > 0.0 ? 1.0 / len : 0.0;

    float n0 = snoise3(vec3(uv * noiseScale, iTime * 0.5)) * 0.5 + 0.5;
    float r0 = mix(mix(innerRadius, 1.0, 0.4), mix(innerRadius, 1.0, 0.6), n0);
    float d0 = distance(uv, (r0 * invLen) * uv);
    float v0 = light1(1.0, 10.0, d0);
    v0 *= smoothstep(r0 * 1.05, r0, len);
    float cl = cos(ang + iTime * 2.0) * 0.5 + 0.5;

    float a = iTime * -1.0;
    vec2 pos = vec2(cos(a), sin(a)) * r0;
    float d = distance(uv, pos);
    float v1 = light2(1.5, 5.0, d);
    v1 *= light1(1.0, 50.0, d0);

    float v2 = smoothstep(1.0, mix(innerRadius, 1.0, n0 * 0.5), len);
    float v3 = smoothstep(innerRadius, mix(innerRadius, 1.0, 0.5), len);

    vec3 col = mix(color1, color2, cl);
    col = mix(color3, col, v0);
    col = (col + v1) * v2 * v3;
    col = clamp(col, 0.0, 1.0);

    return extractAlpha(col);
  }

  vec4 mainImage(vec2 fragCoord) {
    vec2 center = iResolution.xy * 0.5;
    float size = min(iResolution.x, iResolution.y);
    vec2 uv = (fragCoord - center) / size * 2.0;

    float angle = rot;
    float s = sin(angle);
    float c = cos(angle);
    uv = vec2(c * uv.x - s * uv.y, s * uv.x + c * uv.y);

    uv.x += hover * hoverIntensity * 0.1 * sin(uv.y * 10.0 + iTime);
    uv.y += hover * hoverIntensity * 0.1 * sin(uv.x * 10.0 + iTime);

    return draw(uv);
  }

  void main() {
    vec2 fragCoord = vUv * iResolution.xy;
    vec4 col = mainImage(fragCoord);
    gl_FragColor = vec4(col.rgb * col.a, col.a);
  }
`;

/** A WebGL context for the canvas, or null. Probing here (and handing the canvas to ogl) keeps ogl from throwing when there is none. */
function openContext(canvas: HTMLCanvasElement): { version: 1 | 2 } | null {
  if (typeof WebGLRenderingContext === 'undefined') {
    return null;
  }

  if (canvas.getContext('webgl2', CONTEXT_ATTRIBUTES) !== null) {
    return { version: 2 };
  }

  return canvas.getContext('webgl', CONTEXT_ATTRIBUTES) !== null ? { version: 1 } : null;
}

/** The parts of ogl the engine uses, so a test can drive the real engine with stand-ins (WebGL does not exist in the unit-test DOM). */
export interface OglApi {
  readonly Mesh: typeof Mesh;
  readonly Program: typeof Program;
  readonly Renderer: typeof Renderer;
  readonly Triangle: typeof Triangle;
  readonly Vec3: typeof Vec3;
}

export const createOrbEngineWith =
  (ogl: OglApi): OrbEngineFactory =>
  (host, options, onLost) => {
    const { Mesh, Program, Renderer, Triangle, Vec3 } = ogl;
    const canvas = document.createElement('canvas');
    const context = openContext(canvas);
    if (context === null) {
      return Promise.resolve(null);
    }

    const renderer = new Renderer({
      canvas,
      webgl: context.version,
      alpha: true,
      depth: false,
      antialias: true,
      premultipliedAlpha: true,
      dpr: Math.min(window.devicePixelRatio || 1, MAX_DPR),
    });
    const gl = renderer.gl;
    gl.clearColor(0, 0, 0, 0);

    const geometry = new Triangle(gl);
    const program = new Program(gl, {
      vertex: VERTEX,
      fragment: FRAGMENT,
      uniforms: {
        iTime: { value: STILL_TIME },
        iResolution: { value: new Vec3(1, 1, 1) },
        hue: { value: 0 },
        hover: { value: 0 },
        rot: { value: 0 },
        hoverIntensity: { value: 0 },
      },
    });
    // ogl only logs a shader that does not compile or link; an orb that draws nothing must not hide the fallback.
    if (!gl.getProgramParameter(program.program, gl.LINK_STATUS)) {
      program.remove();
      geometry.remove();
      gl.getExtension('WEBGL_lose_context')?.loseContext();
      return Promise.resolve(null);
    }

    const mesh = new Mesh(gl, { geometry, program });
    const uniforms = program.uniforms as Record<string, { value: number | Vec3 }>;

    let animate = options.animate;
    let target = options.intensity;
    let level = animate ? target : 0; // eased towards the target while animating
    let time = STILL_TIME;
    let turn = 0;
    let last = 0;
    let frameId = 0;
    let destroyed = false;

    const draw = (): void => {
      uniforms['iTime'].value = time;
      uniforms['rot'].value = turn;
      uniforms['hover'].value = level;
      uniforms['hoverIntensity'].value = level * THINKING_WOBBLE;
      renderer.render({ scene: mesh });
    };

    const frame = (now: number): void => {
      frameId = requestAnimationFrame(frame);
      if (last !== 0 && now - last < MIN_FRAME_MS) {
        return;
      }

      // The first frame, and the first one after a pause, must not jump: clamp the step.
      const dt = last === 0 ? 0 : Math.min((now - last) / 1000, 0.1);
      last = now;
      level += (target - level) * (1 - Math.exp(-dt * 4));
      time += dt * (1 + level * THINKING_TIME_BOOST);
      turn += dt * level * THINKING_TURN_RATE;
      draw();
    };

    const stop = (): void => {
      cancelAnimationFrame(frameId);
      frameId = 0;
      last = 0;
    };

    const settle = (): void => {
      stop();
      if (animate) {
        frameId = requestAnimationFrame(frame);
      } else {
        level = 0;
        turn = 0;
        time = STILL_TIME;
        draw();
      }
    };

    const resize = (): void => {
      const width = host.clientWidth;
      const height = host.clientHeight;
      if (width === 0 || height === 0 || destroyed) {
        return;
      }

      // The pixel ratio changes with the browser's zoom and with a move to another screen; ogl multiplies by it and sets the canvas's CSS size.
      renderer.dpr = Math.min(window.devicePixelRatio || 1, MAX_DPR);
      renderer.setSize(width, height);
      (uniforms['iResolution'].value as Vec3).set(
        canvas.width,
        canvas.height,
        canvas.width / canvas.height,
      );
      // Resizing a canvas clears it: draw at once, or it stays blank until the next frame (and for good when the orb is still).
      draw();
    };

    const lost = (event: Event): void => {
      event.preventDefault(); // we do not restore: the component shows its plain fallback instead
      stop();
      onLost();
    };

    const observer = typeof ResizeObserver === 'function' ? new ResizeObserver(resize) : null;
    observer?.observe(host);
    canvas.addEventListener('webglcontextlost', lost);
    host.appendChild(canvas);
    resize();
    settle();

    return Promise.resolve<OrbEngine>({
      setIntensity(value) {
        // Eased in `frame`; a still orb (reduced motion) does not change with it.
        target = Math.min(Math.max(value, 0), 1);
      },
      setAnimate(next) {
        if (next !== animate) {
          animate = next;
          settle();
        }
      },
      destroy() {
        if (destroyed) {
          return;
        }

        destroyed = true;
        stop();
        observer?.disconnect();
        canvas.removeEventListener('webglcontextlost', lost);
        canvas.remove();
        program.remove();
        geometry.remove();
        gl.getExtension('WEBGL_lose_context')?.loseContext();
      },
    });
  };

/** The engine the app uses: the real library. */
export const createOrbEngine: OrbEngineFactory = createOrbEngineWith({
  Mesh,
  Program,
  Renderer,
  Triangle,
  Vec3,
});
