import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthSession } from '../../../core/auth/auth-session';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import { LoginPage } from './login.page';

const OK = {
  accessToken: 't',
  tokenType: 'Bearer',
  expiresIn: 900,
  user: {
    id: '1',
    email: 'a@x.test',
    displayName: 'Ada',
    role: 'Viewer',
    department: 'IT',
    language: 'en',
  },
};

// Found in review: a sign-out whose request failed used to look like a success, leaving the refresh cookie valid for the next visitor.
describe('LoginPage after a sign-out that did not reach the server', () => {
  let http: HttpTestingController;

  function setup() {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([errorInterceptor])),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    http = TestBed.inject(HttpTestingController);
    return TestBed.inject(AuthSession);
  }

  afterEach(() => http.verify());

  it('says the session may still be active, and offers another try that clears the warning once the server answers', async () => {
    const session = setup();
    session.login('a@x.test', 'pw').subscribe();
    http.expectOne('/api/auth/login').flush(OK);
    session.logout().subscribe();
    http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));

    const fixture = TestBed.createComponent(LoginPage);
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;

    expect(root.querySelector('.notice')?.textContent).toContain(
      'may still be active for up to 7 days',
    );
    (root.querySelector('.notice button') as HTMLButtonElement).click();
    http.expectOne('/api/auth/logout').flush(null, { status: 204, statusText: 'No Content' });
    await fixture.whenStable();

    expect(root.querySelector('.notice')).toBeNull();
  });

  it('keeps the warning when the second try fails too', async () => {
    const session = setup();
    session.logout().subscribe();
    http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));
    const fixture = TestBed.createComponent(LoginPage);
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;

    (root.querySelector('.notice button') as HTMLButtonElement).click();
    http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));
    await fixture.whenStable();

    expect(root.querySelector('.notice')).not.toBeNull();
  });

  it('shows nothing when the sign-out reached the server', async () => {
    const session = setup();
    session.logout().subscribe();
    http.expectOne('/api/auth/logout').flush(null, { status: 204, statusText: 'No Content' });
    const fixture = TestBed.createComponent(LoginPage);
    await fixture.whenStable();

    expect((fixture.nativeElement as HTMLElement).querySelector('.notice')).toBeNull();
  });
});

describe('LoginPage: one sign-out retry at a time (review round 2)', () => {
  it('disables the button while a retry is on its way, and offers it again if that retry fails', async () => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([errorInterceptor])),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const http = TestBed.inject(HttpTestingController);
    const session = TestBed.inject(AuthSession);
    session.logout().subscribe();
    http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));
    const fixture = TestBed.createComponent(LoginPage);
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;
    const button = () => root.querySelector('.notice button') as HTMLButtonElement;

    button().click();
    await fixture.whenStable();
    expect(button().disabled).toBe(true);
    // A second try while the first is still going does nothing, even when the button is bypassed (a disabled button cannot be clicked).
    (fixture.componentInstance as unknown as { retrySignOut(): void }).retrySignOut();
    const retry = http.expectOne('/api/auth/logout'); // exactly one request is out
    retry.error(new ProgressEvent('error'));
    await fixture.whenStable();

    expect(button().disabled).toBe(false);
    http.verify();
  });
});

describe('LoginPage: not while the previous sign-out is on its way (review round 4)', () => {
  it('says so, does not let anybody sign in, and lets them once the server has answered', async () => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([errorInterceptor])),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const http = TestBed.inject(HttpTestingController);
    TestBed.inject(AuthSession).logout().subscribe();
    const logout = http.expectOne('/api/auth/logout'); // the server has not answered yet
    const fixture = TestBed.createComponent(LoginPage);
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;
    const type = async (selector: string, value: string) => {
      const input = root.querySelector(selector) as HTMLInputElement;
      input.value = value;
      input.dispatchEvent(new Event('input'));
      await fixture.whenStable();
    };
    // The password step is where the Sign in button is: walk to it.
    await type('input[aria-label=Email]', 'a@x.test');
    (root.querySelector('button[aria-label="Continue with email"]') as HTMLButtonElement).click();
    await fixture.whenStable();
    await type('input[aria-label=Password]', 'pw');
    const submit = () => root.querySelector('button[type=submit]') as HTMLButtonElement;

    expect(root.textContent).toContain('Finishing signing you out');
    expect(submit().disabled).toBe(true);
    expect(root.querySelector('.overlay')).toBeNull(); // it is not "Signing you in"
    // Even without the button (a keyboard submit, a script): the answer to the sign-out would delete the refresh cookie this sign-in starts.
    (
      fixture.componentInstance as unknown as {
        signIn(credentials: { email: string; password: string }): void;
      }
    ).signIn({ email: 'a@x.test', password: 'pw' });
    http.expectNone('/api/auth/login');

    logout.flush(null, { status: 204, statusText: 'No Content' });
    await fixture.whenStable();

    expect(root.textContent).not.toContain('Finishing signing you out');
    expect(submit().disabled).toBe(false);
    http.verify();
  });
});
