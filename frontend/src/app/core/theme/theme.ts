import { DOCUMENT } from '@angular/common';
import { Injectable, computed, inject, signal } from '@angular/core';
import { revealFrom, type RevealOrigin } from './theme-reveal';

/** The Agent Console template's four palettes (ADR-016). The values live in `styles.scss`, one rule per name. */
export const THEME_NAMES = ['sage', 'paper', 'lilac', 'night'] as const;
export type ThemeName = (typeof THEME_NAMES)[number];

export const THEME_LABELS: Record<ThemeName, string> = {
  sage: 'Sage',
  paper: 'Paper',
  lilac: 'Lilac',
  night: 'Night',
};

/** Sage is the template's own default. The system's light or dark setting is deliberately not consulted: the owner asked for these colours. */
export const DEFAULT_THEME: ThemeName = 'sage';

export const THEME_KEY = 'documind.theme';

export const isThemeName = (value: unknown): value is ThemeName =>
  typeof value === 'string' && (THEME_NAMES as readonly string[]).includes(value);

/**
 * Which palette the app wears. The choice is the name of a palette and nothing else, kept in this browser so a reload keeps it; the
 * access token is never kept there (ADR-013, and a test pins that this is the only file that touches the storage).
 */
@Injectable({ providedIn: 'root' })
export class Theme {
  private readonly document = inject(DOCUMENT);
  private readonly root = this.document.documentElement;
  private readonly storage = this.document.defaultView;

  readonly current = signal<ThemeName>(DEFAULT_THEME);
  readonly isNight = computed(() => this.current() === 'night');
  /** The light palette the day and night toggle returns to: the last one chosen this visit, sage after a reload. */
  private day: ThemeName = DEFAULT_THEME;

  constructor() {
    const saved = this.read();
    if (saved !== null) {
      this.current.set(saved);
      if (saved !== 'night') {
        this.day = saved;
      }
    }
    this.paint();
  }

  /**
   * Anything that is not one of the four names is ignored. With an `origin` (where the person pressed) the new palette grows out of that
   * point as a circle with a blurred edge, where the browser can do that and the person has not asked for less motion.
   */
  choose(name: string, origin: RevealOrigin | null = null): void {
    if (!isThemeName(name)) {
      return;
    }

    this.current.set(name);
    if (name !== 'night') {
      this.day = name;
    }
    revealFrom(this.document, origin, () => this.paint());
    try {
      this.storage?.localStorage.setItem(THEME_KEY, name);
    } catch {
      // Storage can be blocked (a private window, site data switched off). The choice then lasts until the page is closed.
    }
  }

  /** The day and night toggle: night when it is day, and the day palette that was last in use when it is night. */
  toggleNight(origin: RevealOrigin | null = null): void {
    this.choose(this.isNight() ? this.day : 'night', origin);
  }

  private paint(): void {
    this.root.setAttribute('data-dm-theme', this.current());
  }

  private read(): ThemeName | null {
    try {
      const saved = this.storage?.localStorage.getItem(THEME_KEY);
      return isThemeName(saved) ? saved : null;
    } catch {
      return null;
    }
  }
}
