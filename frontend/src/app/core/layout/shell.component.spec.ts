import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Component, inject } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import type { Role } from '../../shared/api/models';
import { CURRENT_ROLE } from '../../shared/auth/current-role';
import { AuthSession } from '../auth/auth-session';
import { ShellComponent } from './shell.component';

@Component({ template: '' })
class Empty {}

async function render(role: Role) {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideRouter([
        { path: 'login', component: Empty },
        { path: '**', component: Empty },
      ]),
      { provide: CURRENT_ROLE, useFactory: () => inject(AuthSession).role },
    ],
  });
  TestBed.inject(AuthSession).login('a@x.test', 'pw').subscribe();
  TestBed.inject(HttpTestingController)
    .expectOne('/api/auth/login')
    .flush({
      accessToken: 't',
      tokenType: 'Bearer',
      expiresIn: 900,
      user: {
        id: '1',
        email: 'a@x.test',
        displayName: 'Ada Lovelace',
        role,
        department: 'IT',
        language: 'en',
      },
    });

  const fixture = TestBed.createComponent(ShellComponent);
  await fixture.whenStable();
  return { fixture, root: fixture.nativeElement as HTMLElement };
}

const menuItem = (label: string) =>
  Array.from(document.querySelectorAll<HTMLElement>('[mat-menu-item]')).find(
    (item) => item.textContent?.trim() === label,
  );

const openAccountMenu = async (fixture: { whenStable(): Promise<unknown> }, root: HTMLElement) => {
  (root.querySelector('header button[aria-label="Account menu"]') as HTMLButtonElement).click();
  await fixture.whenStable();
};

const navLabels = (root: HTMLElement) =>
  Array.from(root.querySelectorAll('nav a')).map((a) => a.textContent?.trim());

describe('ShellComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('names the product, the user and their role, and has one main landmark for the page', async () => {
    const { root } = await render('Manager');

    expect(root.querySelector('.brand')?.textContent).toContain('DocuMind');
    expect(root.querySelector('header button[aria-label="Account menu"]')?.textContent).toContain(
      'Ada Lovelace (Manager)',
    );
    expect(root.querySelectorAll('main')).toHaveLength(1);
    expect(root.querySelector('main router-outlet')).not.toBeNull();
  });

  it('marks the page you are on, for sight and for screen readers', async () => {
    const { fixture, root } = await render('Viewer');

    await TestBed.inject(Router).navigateByUrl('/folders');
    fixture.detectChanges();

    const link = (name: string) =>
      Array.from(root.querySelectorAll('nav a')).find((a) => a.textContent?.trim() === name);
    expect(link('Folders')?.classList.contains('active')).toBe(true);
    expect(link('Folders')?.getAttribute('aria-current')).toBe('page');
    expect(link('Chat')?.classList.contains('active')).toBe(false);
    expect(link('Chat')?.getAttribute('aria-current')).toBeNull();
  });

  it('publishes the measured height of its title bar (it wraps on a narrow screen), so the chat can be as tall as the window minus the bar', async () => {
    let notify: () => void = () => undefined;
    const watched = { observed: 0, disconnected: 0 };
    vi.stubGlobal(
      'ResizeObserver',
      class {
        constructor(callback: () => void) {
          notify = callback;
        }
        observe(): void {
          watched.observed++;
        }
        disconnect(): void {
          watched.disconnected++;
        }
      },
    );
    const { fixture, root } = await render('Viewer');
    const host = fixture.nativeElement as HTMLElement;
    expect(host.style.getPropertyValue('--dm-bar-height')).toBe(''); // not measured yet: the stylesheet's default applies

    Object.defineProperty(root.querySelector('header'), 'offsetHeight', {
      configurable: true,
      value: 72,
    });
    notify();
    fixture.detectChanges();

    expect(host.style.getPropertyValue('--dm-bar-height')).toBe('72px');

    // The bar becomes one row again (a window made wider): the published height follows it down, it is not a ratchet.
    Object.defineProperty(root.querySelector('header'), 'offsetHeight', {
      configurable: true,
      value: 50,
    });
    notify();
    fixture.detectChanges();
    expect(host.style.getPropertyValue('--dm-bar-height')).toBe('50px');

    fixture.destroy();
    expect(watched).toEqual({ observed: 2, disconnected: 1 }); // the bar and the navigation; the observer goes with the shell
    vi.unstubAllGlobals();
  });

  describe('the day and night toggle', () => {
    afterEach(() => {
      localStorage.clear();
      document.documentElement.removeAttribute('data-dm-theme');
    });

    const toggle = (root: HTMLElement) =>
      root.querySelector<HTMLButtonElement>('app-theme-toggle button');

    it('is a switch named "Night mode" in the title bar, off while the page is sage', async () => {
      const { root } = await render('Viewer');

      expect(toggle(root)?.getAttribute('aria-label')).toBe('Night mode');
      expect(toggle(root)?.getAttribute('aria-pressed')).toBe('false');
    });

    it('switches to night and back to the day palette that was in use, saying so with aria-pressed', async () => {
      const { fixture, root } = await render('Viewer');
      await openAccountMenu(fixture, root);
      (menuItem('Lilac') as HTMLButtonElement).click();
      await fixture.whenStable();

      toggle(root)?.click();
      await fixture.whenStable();
      fixture.detectChanges();
      expect(document.documentElement.getAttribute('data-dm-theme')).toBe('night');
      expect(toggle(root)?.getAttribute('aria-pressed')).toBe('true');

      toggle(root)?.click();
      await fixture.whenStable();
      fixture.detectChanges();
      expect(document.documentElement.getAttribute('data-dm-theme')).toBe('lilac');
      expect(toggle(root)?.getAttribute('aria-pressed')).toBe('false');
    });

    it('grows the new palette from the middle of the button', async () => {
      const { root } = await render('Viewer');
      const start = vi.fn((update: () => void) => {
        update();
        return { ready: new Promise(() => undefined), finished: new Promise(() => undefined) };
      });
      (document as unknown as Record<string, unknown>)['startViewTransition'] = start;
      vi.stubGlobal('matchMedia', () => ({ matches: false }));
      const button = toggle(root) as HTMLButtonElement;
      button.getBoundingClientRect = () =>
        ({ left: 900, top: 10, width: 32, height: 32 }) as DOMRect;

      button.click();

      expect(start).toHaveBeenCalledTimes(1);
      expect(document.documentElement.style.getPropertyValue('--dm-reveal-x')).toBe('916px');
      expect(document.documentElement.style.getPropertyValue('--dm-reveal-y')).toBe('26px');
      delete (document as unknown as Record<string, unknown>)['startViewTransition'];
      vi.unstubAllGlobals();
      for (const name of ['--dm-reveal-x', '--dm-reveal-y', '--dm-reveal-soft']) {
        document.documentElement.style.removeProperty(name);
      }
    });

    it('changes no palette name but night and the remembered day one', async () => {
      const { root } = await render('Viewer');

      toggle(root)?.click();

      expect(localStorage.getItem('documind.theme')).toBe('night');
    });
  });

  describe('the theme choice', () => {
    afterEach(() => {
      localStorage.clear();
      document.documentElement.removeAttribute('data-dm-theme');
    });

    it('offers the four palettes in the account menu as radio items, with the one in use checked', async () => {
      const { fixture, root } = await render('Viewer');
      await openAccountMenu(fixture, root);

      const radios = Array.from(document.querySelectorAll<HTMLElement>('[role="menuitemradio"]'));
      expect(radios.map((item) => item.textContent?.trim())).toEqual([
        'Sage',
        'Paper',
        'Lilac',
        'Night',
      ]);
      expect(radios.map((item) => item.getAttribute('aria-checked'))).toEqual([
        'true',
        'false',
        'false',
        'false',
      ]);
      expect(document.querySelector('[role="group"][aria-label="Theme"]')).not.toBeNull();
    });

    it('paints a swatch in each item with the palette it stands for', async () => {
      const { fixture, root } = await render('Viewer');
      await openAccountMenu(fixture, root);

      const swatches = Array.from(document.querySelectorAll('.swatch')).map((swatch) =>
        swatch.getAttribute('data-dm-theme'),
      );
      expect(swatches).toEqual(['sage', 'paper', 'lilac', 'night']);
      expect(document.querySelector('.swatch')?.getAttribute('aria-hidden')).toBe('true');
    });

    it('changes the palette of the whole page when one is chosen, and remembers it', async () => {
      const { fixture, root } = await render('Viewer');
      await openAccountMenu(fixture, root);

      (menuItem('Night') as HTMLButtonElement).click();
      await fixture.whenStable();

      expect(document.documentElement.getAttribute('data-dm-theme')).toBe('night');
      expect(localStorage.getItem('documind.theme')).toBe('night');

      await openAccountMenu(fixture, root);
      expect(menuItem('Night')?.getAttribute('aria-checked')).toBe('true');
      expect(menuItem('Sage')?.getAttribute('aria-checked')).toBe('false');
    });

    it('keeps Sign out in the menu, after the themes', async () => {
      const { fixture, root } = await render('Viewer');
      await openAccountMenu(fixture, root);

      const items = Array.from(document.querySelectorAll('[mat-menu-item]')).map((item) =>
        item.textContent?.trim(),
      );
      expect(items).toEqual(['Sage', 'Paper', 'Lilac', 'Night', 'Sign out']);
    });
  });

  describe('switching tabs', () => {
    // jsdom has no layout: give each tab a place, one hundred pixels apart, so that "where the pill is" means something.
    const placeTabs = () => {
      const index = (element: HTMLElement) =>
        Array.from(element.parentElement?.querySelectorAll('a') ?? []).indexOf(
          element as HTMLAnchorElement,
        );
      const define = (name: string, value: (element: HTMLElement) => number) => {
        originals.set(name, Object.getOwnPropertyDescriptor(HTMLElement.prototype, name));
        Object.defineProperty(HTMLElement.prototype, name, {
          configurable: true,
          get(this: HTMLElement) {
            return this.closest('nav') ? value(this) : 0;
          },
        });
      };
      define('offsetLeft', (element) => index(element) * 100);
      define('offsetTop', () => 0);
      define('offsetWidth', () => 80);
      define('offsetHeight', () => 30);
    };
    const originals = new Map<string, PropertyDescriptor | undefined>();
    const unplaceTabs = () => {
      for (const [name, descriptor] of originals) {
        if (descriptor) {
          Object.defineProperty(HTMLElement.prototype, name, descriptor);
        }
      }
      originals.clear();
    };
    const pill = (root: HTMLElement) => root.querySelector<HTMLElement>('nav .pill');
    const settle = async (fixture: { detectChanges(): void; whenStable(): Promise<unknown> }) => {
      await fixture.whenStable();
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    };

    afterEach(unplaceTabs);

    it('puts a pill behind the active tab, and slides it to the tab you switch to', async () => {
      placeTabs();
      const { fixture, root } = await render('Viewer');
      const router = TestBed.inject(Router);

      await router.navigateByUrl('/chat');
      await settle(fixture);
      expect(pill(root)?.style.transform).toBe('translate(0px, 0px)');
      expect(pill(root)?.style.width).toBe('80px');
      expect(pill(root)?.getAttribute('aria-hidden')).toBe('true');
      expect(root.querySelector('nav')?.classList.contains('sliding')).toBe(true);

      await router.navigateByUrl('/folders');
      await settle(fixture);
      expect(pill(root)?.style.transform).toBe('translate(100px, 0px)');
      expect(root.querySelectorAll('nav .pill')).toHaveLength(1);
    });

    it('slides the pill to the Settings tab, the third, and back (M5 A3)', async () => {
      placeTabs();
      const { fixture, root } = await render('Viewer');
      const router = TestBed.inject(Router);

      await router.navigateByUrl('/folders');
      await settle(fixture);
      expect(pill(root)?.style.transform).toBe('translate(100px, 0px)');

      await router.navigateByUrl('/settings');
      await settle(fixture);
      expect(pill(root)?.style.transform).toBe('translate(200px, 0px)');
      expect(pill(root)?.style.width).toBe('80px');
      expect(root.querySelectorAll('nav .pill')).toHaveLength(1);

      await router.navigateByUrl('/chat');
      await settle(fixture);
      expect(pill(root)?.style.transform).toBe('translate(0px, 0px)');
    });

    it('lets go of the pill on a page that is not a tab, and the next tab gets it back in place', async () => {
      placeTabs();
      const { fixture, root } = await render('Viewer');
      const router = TestBed.inject(Router);
      await router.navigateByUrl('/folders');
      await settle(fixture);
      expect(pill(root)).not.toBeNull();

      await router.navigateByUrl('/nowhere');
      await settle(fixture);
      expect(pill(root)).toBeNull();
      expect(root.querySelector('nav')?.classList.contains('sliding')).toBe(false); // the tab paints its own background again

      await router.navigateByUrl('/chat');
      await settle(fixture);
      expect(pill(root)?.style.transform).toBe('translate(0px, 0px)');
    });

    it('draws no pill where nothing has been laid out (the active tab then paints its own background)', async () => {
      const { fixture, root } = await render('Viewer');

      await TestBed.inject(Router).navigateByUrl('/folders');
      await settle(fixture);

      expect(pill(root)).toBeNull();
      const active = root.querySelector('nav a.active') as HTMLElement;
      expect(active.textContent).toContain('Folders');
    });

    it('follows the navigation when it is resized (a narrow window wraps the bar, the admin links arrive)', async () => {
      placeTabs();
      let notify: () => void = () => undefined;
      vi.stubGlobal(
        'ResizeObserver',
        class {
          constructor(callback: () => void) {
            notify = callback;
          }
          observe(): void {
            return undefined;
          }
          disconnect(): void {
            return undefined;
          }
        },
      );
      const { fixture, root } = await render('Viewer');
      await TestBed.inject(Router).navigateByUrl('/folders');
      await settle(fixture);
      expect(pill(root)?.style.transform).toBe('translate(100px, 0px)');

      Object.defineProperty(HTMLElement.prototype, 'offsetTop', {
        configurable: true,
        get(this: HTMLElement) {
          return this.closest('nav') ? 34 : 0; // the second row
        },
      });
      notify();
      fixture.detectChanges();

      expect(pill(root)?.style.transform).toBe('translate(100px, 34px)');
      vi.unstubAllGlobals();
    });
  });

  it('offers an Admin the admin pages, after Settings', async () => {
    const { root } = await render('Admin');

    expect(navLabels(root)).toEqual([
      'Chat',
      'Folders',
      'Settings',
      'Users',
      'Permissions',
      'Audit',
    ]);
  });

  it.each<Role>(['Viewer', 'Manager'])(
    'does not offer a %s the admin pages (the server and the route guard refuse them anyway), only Settings after Folders',
    async (role) => {
      const { root } = await render(role);

      expect(navLabels(root)).toEqual(['Chat', 'Folders', 'Settings']);
    },
  );

  describe('the Settings tab (M5 A3)', () => {
    const settingsLink = (root: HTMLElement) =>
      Array.from(root.querySelectorAll('nav a')).find((a) => a.textContent?.trim() === 'Settings');

    it.each<Role>(['Viewer', 'Manager', 'Admin'])(
      'is offered to a %s, as a link to /settings',
      async (role) => {
        const { root } = await render(role);

        expect(settingsLink(root)?.getAttribute('href')).toBe('/settings');
      },
    );

    it('is marked as the page you are on, for sight and for screen readers, and then Folders is not', async () => {
      const { fixture, root } = await render('Viewer');

      await TestBed.inject(Router).navigateByUrl('/settings');
      fixture.detectChanges();

      expect(settingsLink(root)?.classList.contains('active')).toBe(true);
      expect(settingsLink(root)?.getAttribute('aria-current')).toBe('page');
      const folders = Array.from(root.querySelectorAll('nav a')).find(
        (a) => a.textContent?.trim() === 'Folders',
      );
      expect(folders?.classList.contains('active')).toBe(false);
      expect(folders?.getAttribute('aria-current')).toBeNull();
    });
  });

  it('signs out on the server, forgets the user and shows the login page', async () => {
    const { fixture, root } = await render('Viewer');
    const router = TestBed.inject(Router);
    const navigate = vi.spyOn(router, 'navigateByUrl');

    (root.querySelector('header button[aria-label="Account menu"]') as HTMLButtonElement).click();
    await fixture.whenStable();
    (menuItem('Sign out') as HTMLButtonElement).click();

    // At once, before the server has answered: a slow or hung sign-out must not leave the page on screen (still polling, still offering a
    // question box) for as long as the request takes. A request it made in that time would have no token.
    expect(navigate).toHaveBeenCalledWith('/login');
    expect(TestBed.inject(AuthSession).isAuthenticated()).toBe(false);

    TestBed.inject(HttpTestingController)
      .expectOne('/api/auth/logout')
      .flush(null, { status: 204, statusText: 'No Content' });
    await fixture.whenStable();

    expect(TestBed.inject(AuthSession).isAuthenticated()).toBe(false);
  });
});
