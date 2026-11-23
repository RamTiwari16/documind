import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { MatMenu, MatMenuItem, MatMenuTrigger } from '@angular/material/menu';
import { Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { HasRoleDirective } from '../../shared/directives/has-role.directive';
import { AuthSession } from '../auth/auth-session';
import { THEME_LABELS, THEME_NAMES, Theme } from '../theme/theme';
import { ThemeToggleComponent } from '../theme/theme-toggle.component';

/** Where the active tab is inside the navigation, in pixels: what the sliding pill is drawn from. */
interface PillBox {
  x: number;
  y: number;
  width: number;
  height: number;
}

/**
 * The frame around every signed-in screen: the product name, the navigation for this user's role, the theme choice and the sign-out menu.
 * The admin links are hidden from other roles for tidiness only; the admin routes and the API refuse them anyway (ADR-013).
 * Switching tabs is animated (ADR-016): a pill slides from the old tab to the new one, and the new page settles in (`styles.scss`).
 */
@Component({
  selector: 'app-shell',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    RouterOutlet,
    RouterLink,
    RouterLinkActive,
    MatMenu,
    MatMenuItem,
    MatMenuTrigger,
    HasRoleDirective,
    ThemeToggleComponent,
  ],
  // The title bar wraps on a narrow screen, so its height is measured and published: the chat is as tall as the window minus the real bar.
  host: { '[style.--dm-bar-height]': 'barSize()' },
  styles: `
    header {
      box-sizing: border-box;
      position: relative;
      z-index: 2;
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 0.25rem 0.5rem;
      /* A literal, not --dm-bar-height: that variable is this bar's own measured height, and a minimum taken from it could never shrink again. */
      min-height: 3.125rem;
      padding: 0.25rem 0.75rem;
      border-bottom: 1px solid var(--dm-rule);
    }
    .brand {
      display: flex;
      align-items: center;
      gap: 0.55rem;
      margin-right: 0.75rem;
      color: var(--dm-ink);
      text-decoration: none;
      font-family: var(--dm-mono);
      font-size: 0.6875rem;
      font-weight: 800;
      letter-spacing: 0.14em;
      text-transform: uppercase;
    }
    .logo {
      display: grid;
      place-items: center;
      width: 1.5rem;
      height: 1.5rem;
    }
    nav {
      position: relative;
      display: flex;
      flex-wrap: wrap;
      gap: 0.125rem;
    }
    nav a,
    .account {
      display: inline-flex;
      align-items: center;
      height: 1.875rem;
      padding: 0 0.75rem;
      border-radius: 999px;
      color: var(--dm-ink);
      font-size: 0.8125rem;
      font-weight: 600;
      text-decoration: none;
      transition:
        background-color 0.2s ease,
        color 0.3s ease;
    }
    nav a {
      position: relative;
      z-index: 1;
    }
    nav a:hover,
    .account:hover {
      background: var(--dm-rule);
    }
    nav a.active {
      background: var(--dm-ink);
      color: var(--dm-surface);
    }
    /* Once the pill is in place it is the active tab's background, and the tab itself goes clear so the pill can slide behind it. */
    nav.sliding a.active {
      background: transparent;
    }
    .pill {
      position: absolute;
      top: 0;
      left: 0;
      border-radius: 999px;
      background: var(--dm-ink);
      pointer-events: none;
      /* The pill is made anew whenever it first appears (an element has no transition on its first style), so only moves are animated. */
      transition:
        transform 0.4s var(--dm-ease),
        width 0.4s var(--dm-ease),
        height 0.4s var(--dm-ease);
    }
    .menu-group {
      padding: 0.25rem 0 0;
    }
    .menu-group .dm-caption {
      margin: 0.25rem 1rem 0.125rem;
    }
    .swatch {
      display: inline-block;
      flex: none;
      width: 1rem;
      height: 1rem;
      margin-right: 0.75rem;
      border-radius: 50%;
      background: var(--dm-surface);
      box-shadow: inset 0 0 0 2px var(--dm-ink);
      vertical-align: middle;
      transition: box-shadow 0.25s ease;
    }
    [aria-checked='true'] .swatch {
      box-shadow:
        inset 0 0 0 2px var(--dm-ink),
        0 0 0 2px var(--mat-sys-surface-container),
        0 0 0 3.5px var(--dm-ink);
    }
    [aria-checked='true'] .choice {
      font-weight: 700;
    }
    .menu-rule {
      height: 1px;
      margin: 0.25rem 0;
      background: var(--dm-rule);
    }
    .spacer {
      flex: 1 1 auto;
    }
    .account {
      max-width: 16rem;
      border: 0;
      background: none;
      font-family: inherit;
      cursor: pointer;
    }
    .account .name {
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .account .role {
      margin-left: 0.35rem;
      color: var(--dm-muted);
      font-family: var(--dm-mono);
      font-size: 0.6875rem;
      font-weight: 500;
      white-space: nowrap;
    }
  `,
  template: `
    <header #bar>
      <a class="brand" routerLink="/">
        <svg class="logo" viewBox="0 0 24 24" aria-hidden="true" focusable="false">
          <circle cx="12" cy="12" r="8.5" fill="none" stroke="currentColor" stroke-width="2.4" />
          <circle cx="18.2" cy="6" r="2.4" fill="currentColor" />
        </svg>
        <span>DocuMind</span>
      </a>
      <nav #nav aria-label="Main" [class.sliding]="pill() !== null">
        @if (pill(); as box) {
          <span
            class="pill"
            aria-hidden="true"
            [style.width.px]="box.width"
            [style.height.px]="box.height"
            [style.transform]="'translate(' + box.x + 'px, ' + box.y + 'px)'"
          ></span>
        }
        <a
          routerLink="/chat"
          routerLinkActive="active"
          ariaCurrentWhenActive="page"
          (isActiveChange)="refreshPill()"
          >Chat</a
        >
        <a
          routerLink="/folders"
          routerLinkActive="active"
          ariaCurrentWhenActive="page"
          (isActiveChange)="refreshPill()"
          >Folders</a
        >
        <a
          routerLink="/settings"
          routerLinkActive="active"
          ariaCurrentWhenActive="page"
          (isActiveChange)="refreshPill()"
          >Settings</a
        >
        <ng-container *appHasRole="'Admin'">
          <a
            routerLink="/admin/users"
            routerLinkActive="active"
            ariaCurrentWhenActive="page"
            (isActiveChange)="refreshPill()"
          >
            Users
          </a>
          <a
            routerLink="/admin/permissions"
            routerLinkActive="active"
            ariaCurrentWhenActive="page"
            (isActiveChange)="refreshPill()"
          >
            Permissions
          </a>
          <a
            routerLink="/admin/audit"
            routerLinkActive="active"
            ariaCurrentWhenActive="page"
            (isActiveChange)="refreshPill()"
          >
            Audit
          </a>
        </ng-container>
      </nav>
      <span class="spacer"></span>
      <app-theme-toggle />
      @if (session.user(); as user) {
        <button
          class="account"
          type="button"
          [matMenuTriggerFor]="account"
          aria-label="Account menu"
        >
          <span class="name">{{ user.displayName }}</span>
          <span class="role">{{ ' (' + user.role + ')' }}</span>
        </button>
        <mat-menu #account="matMenu">
          <div class="menu-group" role="group" aria-label="Theme">
            <p class="dm-caption" aria-hidden="true">Theme</p>
            @for (name of themes; track name) {
              <button
                mat-menu-item
                type="button"
                role="menuitemradio"
                [attr.aria-checked]="theme.current() === name"
                (click)="theme.choose(name)"
              >
                <span class="swatch" [attr.data-dm-theme]="name" aria-hidden="true"></span>
                <span class="choice">{{ labels[name] }}</span>
              </button>
            }
          </div>
          <div class="menu-rule" role="separator"></div>
          <button mat-menu-item type="button" (click)="signOut()">Sign out</button>
        </mat-menu>
      }
    </header>
    <main><router-outlet /></main>
  `,
})
export class ShellComponent {
  protected readonly session = inject(AuthSession);
  protected readonly theme = inject(Theme);
  protected readonly themes = THEME_NAMES;
  protected readonly labels = THEME_LABELS;
  private readonly router = inject(Router);
  private readonly injector = inject(Injector);
  private readonly bar = viewChild.required<ElementRef<HTMLElement>>('bar');
  private readonly nav = viewChild.required<ElementRef<HTMLElement>>('nav');

  /** Where the active tab is; null while there is no active tab, or before it has been measured (the tab then paints its own background). */
  protected readonly pill = signal<PillBox | null>(null);
  private pillRefreshQueued = false;

  /** The measured height of the title bar in pixels; null until it is measured (the stylesheet's default applies meanwhile). */
  protected readonly barHeight = signal<number | null>(null);
  protected readonly barSize = computed(() => {
    const height = this.barHeight();
    return height === null ? null : `${height}px`;
  });

  constructor() {
    const destroyRef = inject(DestroyRef);
    afterNextRender(() => {
      if (typeof ResizeObserver !== 'function') {
        return;
      }

      const bar = this.bar().nativeElement;
      // The bar wraps on a narrow screen and the navigation grows when the admin links appear: either moves the active tab.
      const observer = new ResizeObserver(() => {
        this.barHeight.set(bar.offsetHeight);
        this.measurePill();
      });
      observer.observe(bar);
      observer.observe(this.nav().nativeElement);
      destroyRef.onDestroy(() => observer.disconnect());
    });
  }

  /**
   * A tab became active or stopped being active. The router updates every tab in turn, so the pill is placed once they have all been
   * updated and drawn (after the render), not at the first of those changes, when it would see no active tab at all and let go of the pill.
   */
  protected refreshPill(): void {
    if (this.pillRefreshQueued) {
      return;
    }

    this.pillRefreshQueued = true;
    afterNextRender(
      () => {
        this.pillRefreshQueued = false;
        this.measurePill();
      },
      { injector: this.injector },
    );
  }

  private measurePill(): void {
    const tab = this.nav().nativeElement.querySelector<HTMLElement>('a.active');
    if (tab === null || tab.offsetWidth === 0) {
      // No tab is active (a page of its own, such as "not allowed"), or nothing has been laid out: no pill, and the next one appears in place.
      this.pill.set(null);
      return;
    }

    this.pill.set({
      x: tab.offsetLeft,
      y: tab.offsetTop,
      width: tab.offsetWidth,
      height: tab.offsetHeight,
    });
  }

  /**
   * The session is forgotten at once (`logout()` clears it before it calls the server), and so is the screen: the page must not stay up for
   * the length of a slow or hung sign-out request, still polling and still offering a question box. The login page shows the warning if the
   * server was not reached, when the answer (or the time limit) arrives. (The login page is a small lazy chunk: on a dead network the
   * navigation can wait for it. What keeps the session ended in the meantime is not this but the rule that a request that carried no token is
   * never refreshed for, see the auth interceptor.)
   */
  protected signOut(): void {
    this.session.logout().subscribe();
    void this.router.navigateByUrl('/login');
  }
}
