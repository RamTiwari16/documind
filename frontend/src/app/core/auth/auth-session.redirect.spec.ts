import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { AuthSession } from './auth-session';

@Component({ template: '' })
class Empty {}

// Found in review (round 4): a late failure sent a user who had just signed out to /login a second time, with the page they had left as the
// returnUrl, while the first trip (the login page is a lazy chunk) was still on its way. These use the real router, because the bug lives in
// what the router reports while a navigation is pending.
describe('AuthSession.redirectToLogin', () => {
  function setup(loginPage: () => Promise<typeof Empty>) {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([
          { path: 'chat', component: Empty },
          { path: 'login', loadComponent: loginPage },
        ]),
      ],
    });
    return { router: TestBed.inject(Router), session: TestBed.inject(AuthSession) };
  }

  it('does not send the user there again while the trip to the login page is still under way (and so leaves no returnUrl behind)', async () => {
    const { router, session } = setup(() => new Promise(() => undefined)); // the login chunk has not arrived
    await router.navigateByUrl('/chat');
    void router.navigateByUrl('/login'); // the shell's sign-out
    await vi.waitFor(() => expect(router.currentNavigation()).not.toBeNull());
    const navigate = vi.spyOn(router, 'navigate');

    session.redirectToLogin(); // a failure that was already on its way arrives

    expect(navigate).not.toHaveBeenCalled();
  });

  it('still goes to the login page when the user is somewhere else and is not already on the way there', async () => {
    const { router, session } = setup(async () => Empty);
    await router.navigateByUrl('/chat');
    const navigate = vi.spyOn(router, 'navigate');

    session.redirectToLogin();

    expect(navigate).toHaveBeenCalledWith(['/login'], { queryParams: { returnUrl: '/chat' } });
  });

  it('redirects again for a later expiry once the first trip has finished (the guard against duplicates does not stay on)', async () => {
    const { router, session } = setup(async () => Empty);
    await router.navigateByUrl('/chat');
    const navigate = vi.spyOn(router, 'navigate');

    session.redirectToLogin();
    await vi.waitFor(() => expect(router.url).toMatch(/^\/login/));
    await router.navigateByUrl('/chat'); // signed in again, and the session expires again
    session.redirectToLogin();
    await vi.waitFor(() => expect(router.url).toMatch(/^\/login/));

    expect(navigate).toHaveBeenCalledTimes(2);
  });

  it('does not stay off when the router throws', async () => {
    const { router, session } = setup(async () => Empty);
    await router.navigateByUrl('/chat');
    const navigate = vi.spyOn(router, 'navigate').mockImplementationOnce(() => {
      throw new Error('the router is gone');
    });

    expect(() => session.redirectToLogin()).toThrow('the router is gone');
    session.redirectToLogin();

    expect(navigate).toHaveBeenCalledTimes(2);
  });
});
