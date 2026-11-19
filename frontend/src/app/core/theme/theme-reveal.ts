/** Where the circle grows from: the centre of the button that was pressed, in viewport pixels. */
export interface RevealOrigin {
  readonly x: number;
  readonly y: number;
}

/** How wide the blurred rim of the circle is, in pixels. */
export const REVEAL_SOFT_PX = 160;
export const REVEAL_MS = 900;
/** The layer of the transition that shows the new page, and the one that is masked by the growing circle (`styles.scss`). */
export const REVEAL_LAYER = '::view-transition-new(root)';

/** The part of the View Transitions API this uses (not in every browser, and not in the DOM typings of every version). */
interface ViewTransitionLike {
  readonly ready: Promise<unknown>;
  readonly finished: Promise<unknown>;
}
type StartViewTransition = (update: () => void) => ViewTransitionLike;

let running: Animation | null = null;
let latest: ViewTransitionLike | null = null;

/**
 * Runs `update` (which must change the page's look at once, synchronously) so that the new look grows out of `origin` as a circle with a soft,
 * blurred edge. Where that cannot be done (no View Transitions in this browser, or a person who asked for less motion, or no origin), `update`
 * simply runs, and the change is instant. `update` runs exactly once either way. Never throws because of the animation.
 */
export function revealFrom(
  document: Document,
  origin: RevealOrigin | null,
  update: () => void,
): void {
  const root = document.documentElement;
  const view = document.defaultView;
  const start = (document as unknown as { startViewTransition?: StartViewTransition })
    .startViewTransition;
  const calm = view?.matchMedia?.('(prefers-reduced-motion: reduce)').matches ?? false;
  if (origin === null || typeof start !== 'function' || calm || !view) {
    update();
    return;
  }

  let transition: ViewTransitionLike;
  try {
    transition = start.call(document, update);
  } catch {
    // The call itself was refused: the page was not changed by it, so make the change here.
    update();
    return;
  }

  // A second press while a circle is growing: the browser skips the first transition, and so does this. The skipped one's end must not
  // clear what the new one is using, hence `latest`.
  running?.cancel();
  running = null;
  latest = transition;

  const reach = Math.hypot(
    Math.max(origin.x, view.innerWidth - origin.x),
    Math.max(origin.y, view.innerHeight - origin.y),
  );
  root.style.setProperty('--dm-reveal-x', `${origin.x}px`);
  root.style.setProperty('--dm-reveal-y', `${origin.y}px`);
  root.style.setProperty('--dm-reveal-soft', `${REVEAL_SOFT_PX}px`);

  const clear = () => {
    if (latest !== transition) {
      return;
    }
    latest = null;
    running?.cancel(); // it holds its last value until the transition is over, then lets go
    running = null;
    for (const name of ['--dm-reveal-x', '--dm-reveal-y', '--dm-reveal-soft']) {
      root.style.removeProperty(name);
    }
  };

  transition.ready
    .then(() => {
      if (latest !== transition) {
        return; // a newer press has taken over before this one was ready
      }
      // The circle's radius grows until its soft rim has left the screen too, so nothing of the old page is left behind. It is animated on
      // the new page's snapshot itself, not on the document: the transition lasts as long as the animations on its own layers do, and an
      // animation anywhere else would let it end at once (the page would jump while the number counted up).
      running = root.animate(
        {
          '--dm-reveal-r': ['0px', `${Math.ceil(reach + REVEAL_SOFT_PX)}px`],
        } as PropertyIndexedKeyframes,
        {
          duration: REVEAL_MS,
          easing: 'cubic-bezier(0.22, 0.7, 0.2, 1)',
          fill: 'forwards',
          pseudoElement: REVEAL_LAYER,
        },
      );
    })
    .catch(() => undefined); // skipped by a newer transition, or the document was hidden: nothing to animate

  transition.finished.then(clear, clear);
}
