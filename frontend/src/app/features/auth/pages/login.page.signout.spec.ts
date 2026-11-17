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

    expect(root.querySelector('[role=status]')?.textContent).toContain(
      'may still be active for up to 7 days',
    );
    (root.querySelector('[role=status] button') as HTMLButtonElement).click();
    http.expectOne('/api/auth/logout').flush(null, { status: 204, statusText: 'No Content' });
    await fixture.whenStable();

    expect(root.querySelector('[role=status]')).toBeNull();
  });

  it('keeps the warning when the second try fails too', async () => {
    const session = setup();
    session.logout().subscribe();
    http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));
    const fixture = TestBed.createComponent(LoginPage);
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;

    (root.querySelector('[role=status] button') as HTMLButtonElement).click();
    http.expectOne('/api/auth/logout').error(new ProgressEvent('error'));
    await fixture.whenStable();

    expect(root.querySelector('[role=status]')).not.toBeNull();
  });

  it('shows nothing when the sign-out reached the server', async () => {
    const session = setup();
    session.logout().subscribe();
    http.expectOne('/api/auth/logout').flush(null, { status: 204, statusText: 'No Content' });
    const fixture = TestBed.createComponent(LoginPage);
    await fixture.whenStable();

    expect((fixture.nativeElement as HTMLElement).querySelector('[role=status]')).toBeNull();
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
    const button = () => root.querySelector('[role=status] button') as HTMLButtonElement;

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
