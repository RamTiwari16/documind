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

const navLabels = (root: HTMLElement) =>
  Array.from(root.querySelectorAll('nav a')).map((a) => a.textContent?.trim());

describe('ShellComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('names the product, the user and their role, and has one main landmark for the page', async () => {
    const { root } = await render('Manager');

    expect(root.querySelector('.brand')?.textContent).toContain('DocuMind');
    expect(root.querySelector('header button')?.textContent).toContain('Ada Lovelace (Manager)');
    expect(root.querySelectorAll('main')).toHaveLength(1);
    expect(root.querySelector('main router-outlet')).not.toBeNull();
  });

  it('offers an Admin the admin pages', async () => {
    const { root } = await render('Admin');

    expect(navLabels(root)).toEqual(['Chat', 'Folders', 'Users', 'Permissions', 'Audit']);
  });

  it.each<Role>(['Viewer', 'Manager'])(
    'does not offer a %s the admin pages (the server and the route guard refuse them anyway)',
    async (role) => {
      const { root } = await render(role);

      expect(navLabels(root)).toEqual(['Chat', 'Folders']);
    },
  );

  it('signs out on the server, forgets the user and shows the login page', async () => {
    const { fixture, root } = await render('Viewer');
    const router = TestBed.inject(Router);
    const navigate = vi.spyOn(router, 'navigateByUrl');

    (root.querySelector('header button[aria-label="Account menu"]') as HTMLButtonElement).click();
    await fixture.whenStable();
    (document.querySelector('button[mat-menu-item]') as HTMLButtonElement).click();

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
