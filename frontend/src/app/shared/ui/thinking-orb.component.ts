import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  ElementRef,
  InjectionToken,
  afterNextRender,
  effect,
  inject,
  input,
  signal,
  viewChild,
} from '@angular/core';
import type { OrbEngine, OrbEngineFactory } from './orb-engine';

/**
 * The WebGL half of the orb. The default loads it (and the ogl library) only when an orb is first shown, so it is in no chunk the first
 * page downloads; tests provide a fake, because WebGL does not exist in the unit-test DOM.
 */
export const ORB_ENGINE = new InjectionToken<OrbEngineFactory>('ORB_ENGINE', {
  providedIn: 'root',
  factory: () => (host, options, onLost) =>
    import('./orb-engine').then((module) => module.createOrbEngine(host, options, onLost)),
});

const REDUCED_MOTION = '(prefers-reduced-motion: reduce)';

/**
 * A glowing orb that swirls gently and, while `active`, turns and wobbles faster: the sign that the assistant is working (the login page
 * shows it while a sign-in is checked, the chat while an answer has not started). Purely decorative, so it is hidden from screen readers;
 * whatever it stands for is also said in words next to it.
 *
 * It asks for nothing from the person (no microphone, no camera), draws one still frame under `prefers-reduced-motion`, and falls back to a
 * plain gradient disc when WebGL is missing, fails or is taken away. (A browser that draws WebGL in software is not told apart: the frame
 * rate is capped instead.)
 */
@Component({
  selector: 'app-thinking-orb',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { 'aria-hidden': 'true' },
  styles: `
    :host {
      display: block;
      position: relative;
      width: 100%;
      aspect-ratio: 1;
    }
    .stage {
      position: absolute;
      inset: 0;
      display: grid;
      place-items: center;
    }
    .fallback {
      position: absolute;
      inset: 14%;
      border-radius: 50%;
      background: radial-gradient(circle at 34% 30%, #4cc2e9 0%, #9c43fe 46%, #101399 100%);
      box-shadow: 0 0 2.5rem 0.4rem rgb(156 67 254 / 0.35);
      animation: breathe 3.2s ease-in-out infinite;
    }
    .fallback.thinking {
      animation-duration: 1.1s;
    }
    @media (prefers-reduced-motion: reduce) {
      .fallback {
        animation: none;
      }
    }
    @keyframes breathe {
      50% {
        transform: scale(0.93);
        opacity: 0.85;
      }
    }
  `,
  template: `
    <div #stage class="stage"></div>
    @if (!live()) {
      <div class="fallback" [class.thinking]="active()"></div>
    }
  `,
})
export class ThinkingOrbComponent {
  /** The assistant is working: the orb turns and wobbles. */
  readonly active = input(false);

  private readonly createEngine = inject(ORB_ENGINE);
  private readonly stage = viewChild.required<ElementRef<HTMLElement>>('stage');

  /** True while a WebGL orb is on screen; false shows the fallback disc. */
  protected readonly live = signal(false);

  private engine: OrbEngine | null = null;
  private destroyed = false;
  private motion: MediaQueryList | null = null;
  private readonly onMotionChange = (): void => this.engine?.setAnimate(!this.reducedMotion());

  constructor() {
    afterNextRender(() => void this.start());

    // The engine reads its own state: this only passes a change on once the engine exists (it is created with the current value).
    effect(() => {
      const intensity = this.active() ? 1 : 0;
      this.engine?.setIntensity(intensity);
    });

    inject(DestroyRef).onDestroy(() => {
      this.destroyed = true;
      this.release();
    });
  }

  private reducedMotion(): boolean {
    return typeof matchMedia === 'function' && matchMedia(REDUCED_MOTION).matches;
  }

  private async start(): Promise<void> {
    let engine: OrbEngine | null;
    try {
      engine = await this.createEngine(
        this.stage().nativeElement,
        { intensity: this.active() ? 1 : 0, animate: !this.reducedMotion() },
        () => this.release(),
      );
    } catch {
      engine = null; // the chunk did not download or the GPU refused: the fallback disc stays
    }

    if (engine === null) {
      return;
    }

    if (this.destroyed) {
      engine.destroy();
      return;
    }

    this.engine = engine;
    // The input may have changed while the engine was loading (a sign-in that started at once): the effect above found no engine then.
    engine.setIntensity(this.active() ? 1 : 0);
    this.live.set(true);
    if (typeof matchMedia === 'function') {
      this.motion = matchMedia(REDUCED_MOTION);
      this.motion.addEventListener('change', this.onMotionChange);
    }
  }

  /** Ends the WebGL orb (on destroy, or when the GPU took the context away) and goes back to the fallback disc. */
  private release(): void {
    this.motion?.removeEventListener('change', this.onMotionChange);
    this.motion = null;
    this.engine?.destroy();
    this.engine = null;
    if (!this.destroyed) {
      this.live.set(false);
    }
  }
}
