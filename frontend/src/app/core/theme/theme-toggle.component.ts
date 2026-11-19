import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { Theme } from './theme';

/**
 * The day and night toggle. Pressing it switches between the day palette and night, and the new palette grows out of this button as a circle
 * with a blurred edge (`theme-reveal.ts`). The accessible name stays "Night mode" and `aria-pressed` says whether it is on, the way a switch
 * is announced; the sun and the moon are decoration that turn into each other.
 * The moon is the Feather icon set's (MIT); the sun is a circle and eight short lines.
 */
@Component({
  selector: 'app-theme-toggle',
  changeDetection: ChangeDetectionStrategy.OnPush,
  styles: `
    :host {
      display: inline-flex;
    }
    button {
      position: relative;
      display: grid;
      place-items: center;
      width: 2rem;
      height: 2rem;
      padding: 0;
      border: 1px solid var(--dm-edge);
      border-radius: 50%;
      background: var(--dm-raised);
      color: var(--dm-ink);
      cursor: pointer;
      transition:
        background-color 0.25s ease,
        transform 0.3s var(--dm-ease);
    }
    button:hover {
      background: var(--dm-sunk);
      transform: rotate(-12deg);
    }
    svg {
      grid-area: 1 / 1;
      width: 1.1rem;
      height: 1.1rem;
      fill: none;
      stroke: currentColor;
      stroke-width: 2;
      stroke-linecap: round;
      stroke-linejoin: round;
      transition:
        transform 0.6s var(--dm-ease),
        opacity 0.35s ease;
    }
    .moon {
      opacity: 0;
      transform: rotate(-70deg) scale(0.3);
    }
    button[aria-pressed='true'] .sun {
      opacity: 0;
      transform: rotate(90deg) scale(0.3);
    }
    button[aria-pressed='true'] .moon {
      opacity: 1;
      transform: none;
    }
  `,
  template: `
    <button
      type="button"
      aria-label="Night mode"
      [attr.aria-pressed]="theme.isNight()"
      (click)="press($event)"
    >
      <svg class="sun" viewBox="0 0 24 24" aria-hidden="true" focusable="false">
        <circle cx="12" cy="12" r="4.5" />
        <path
          d="M12 2v2.5M12 19.5V22M2 12h2.5M19.5 12H22M4.9 4.9l1.8 1.8M17.3 17.3l1.8 1.8M4.9 19.1l1.8-1.8M17.3 6.7l1.8-1.8"
        />
      </svg>
      <svg class="moon" viewBox="0 0 24 24" aria-hidden="true" focusable="false">
        <path d="M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z" />
      </svg>
    </button>
  `,
})
export class ThemeToggleComponent {
  protected readonly theme = inject(Theme);

  protected press(event: MouseEvent): void {
    const box = (event.currentTarget as HTMLElement).getBoundingClientRect();
    this.theme.toggleNight({ x: box.left + box.width / 2, y: box.top + box.height / 2 });
  }
}
