import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Route, Router, UrlSegment, UrlTree, provideRouter } from '@angular/router';
import type { Role } from '../../shared/api/models';
import { AuthSession } from './auth-session';
import { authGuard, guestGuard, roleGuard } from './guards';

const route: Route = {};
const segments: UrlSegment[] = [];

function signIn(role: Role): void {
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
        displayName: 'Ada',
        role,
        department: 'IT',
        language: 'en',
      },
    });
}

function run(guard: ReturnType<typeof roleGuard>): boolean | UrlTree {
  return TestBed.runInInjectionContext(() => guard(route, segments, {} as never)) as
    boolean | UrlTree;
}

describe('route guards', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
  });

  const text = (tree: boolean | UrlTree) =>
    tree instanceof UrlTree ? TestBed.inject(Router).serializeUrl(tree) : String(tree);

  describe('authGuard', () => {
    it('lets a signed-in user through', () => {
      signIn('Viewer');

      expect(run(authGuard)).toBe(true);
    });

    it('sends a signed-out user to the login page', () => {
      expect(text(run(authGuard))).toBe('/login');
    });

    it('remembers where the signed-out user was heading, but only as an in-app path', () => {
      const router = TestBed.inject(Router);
      vi.spyOn(router, 'getCurrentNavigation').mockReturnValue({
        extractedUrl: router.parseUrl('/folders/abc?page=2'),
      } as ReturnType<Router['getCurrentNavigation']>);

      expect(text(run(authGuard))).toBe('/login?returnUrl=%2Ffolders%2Fabc%3Fpage%3D2');
    });
  });

  describe('roleGuard', () => {
    it('lets an Admin into an admin-only route', () => {
      signIn('Admin');

      expect(run(roleGuard('Admin'))).toBe(true);
    });

    it.each<Role>(['Viewer', 'Manager'])(
      'keeps a %s out of an admin-only route and says why',
      (role) => {
        signIn(role);

        expect(text(run(roleGuard('Admin')))).toBe('/forbidden');
      },
    );

    it('accepts any of several roles', () => {
      signIn('Manager');

      expect(run(roleGuard('Admin', 'Manager'))).toBe(true);
    });

    it('sends a signed-out user to the login page, not to "forbidden"', () => {
      expect(text(run(roleGuard('Admin')))).toBe('/login');
    });
  });

  describe('guestGuard', () => {
    it('shows the login page to a signed-out user', () => {
      expect(run(guestGuard)).toBe(true);
    });

    it('sends a signed-in user home', () => {
      signIn('Viewer');

      expect(text(run(guestGuard))).toBe('/');
    });
  });
});
