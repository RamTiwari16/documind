import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { AuthSession } from '../../../core/auth/auth-session';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import { LoginPage } from './login.page';

const OK = {
  accessToken: 't',
  tokenType: 'Bearer',
  expiresIn: 900,
  user: {
    id: '1',
    email: 'ada@example.test',
    displayName: 'Ada',
    role: 'Viewer',
    department: 'IT',
    language: 'en',
  },
};

async function render(returnUrl: string | null = null) {
  TestBed.configureTestingModule({
    providers: [
      // The same error handling as the real app: failures reach the page as ApiError.
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      provideRouter([]),
      {
        provide: ActivatedRoute,
        useValue: {
          snapshot: { queryParamMap: convertToParamMap(returnUrl === null ? {} : { returnUrl }) },
        },
      },
    ],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
  const fixture = TestBed.createComponent(LoginPage);
  await fixture.whenStable();
  const root = fixture.nativeElement as HTMLElement;
  const fill = async (email: string, password: string) => {
    for (const [selector, value] of [
      ['input[type=email]', email],
      ['input[type=password]', password],
    ]) {
      const input = root.querySelector(selector) as HTMLInputElement;
      input.value = value;
      input.dispatchEvent(new Event('input'));
    }
    (root.querySelector('button[type=submit]') as HTMLButtonElement).click();
    await fixture.whenStable();
  };
  return { fixture, root, navigate, fill, http: TestBed.inject(HttpTestingController) };
}

describe('LoginPage', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('signs in and goes to the start page', async () => {
    const { http, navigate, fill } = await render();

    await fill('ada@example.test', 'pw');
    const request = http.expectOne('/api/auth/login');
    expect(request.request.body).toEqual({ email: 'ada@example.test', password: 'pw' });
    request.flush(OK);

    expect(TestBed.inject(AuthSession).isAuthenticated()).toBe(true);
    expect(navigate).toHaveBeenCalledWith('/');
  });

  it('goes back to where the user was heading when that is an in-app path', async () => {
    const { http, navigate, fill } = await render('/folders/abc?page=2');

    await fill('ada@example.test', 'pw');
    http.expectOne('/api/auth/login').flush(OK);

    expect(navigate).toHaveBeenCalledWith('/folders/abc?page=2');
  });

  it.each(['//evil.test', 'https://evil.test', '/\\evil.test', 'javascript:alert(1)', '/login'])(
    'ignores a returnUrl that could leave the app (%s)',
    async (returnUrl) => {
      const { http, navigate, fill } = await render(returnUrl);

      await fill('ada@example.test', 'pw');
      http.expectOne('/api/auth/login').flush(OK);

      expect(navigate).toHaveBeenCalledWith('/');
    },
  );

  it('says the same thing for every 401 (wrong password, unknown email, locked) and stays on the page', async () => {
    const { http, root, navigate, fill, fixture } = await render();

    await fill('ada@example.test', 'wrong');
    http
      .expectOne('/api/auth/login')
      .flush(
        { code: 'Auth.InvalidCredentials', detail: 'whatever the server says' },
        { status: 401, statusText: 'Unauthorized' },
      );
    await fixture.whenStable();

    expect(root.querySelector('[role=alert]')?.textContent).toContain(
      'email or password is not correct',
    );
    expect(root.textContent).not.toContain('whatever the server says');
    expect(navigate).not.toHaveBeenCalled();
    expect(TestBed.inject(AuthSession).isAuthenticated()).toBe(false);
  });

  it('tells the user how long to wait when the server rate-limits sign-ins', async () => {
    const { http, root, fill, fixture } = await render();

    await fill('ada@example.test', 'pw');
    http
      .expectOne('/api/auth/login')
      .flush(null, { status: 429, statusText: 'Too Many', headers: { 'Retry-After': '42' } });
    await fixture.whenStable();

    expect(root.querySelector('[role=alert]')?.textContent).toContain('try again in 42 seconds');
  });

  it('can try again after a failure (the form is not stuck busy)', async () => {
    const { http, fill, fixture, navigate } = await render();

    await fill('ada@example.test', 'wrong');
    http.expectOne('/api/auth/login').flush(null, { status: 401, statusText: 'Unauthorized' });
    await fixture.whenStable();
    await fill('ada@example.test', 'right');
    http.expectOne('/api/auth/login').flush(OK);

    expect(navigate).toHaveBeenCalledTimes(1);
  });

  it('shows a network failure in plain words', async () => {
    const { http, root, fill, fixture } = await render();

    await fill('ada@example.test', 'pw');
    http.expectOne('/api/auth/login').error(new ProgressEvent('error'));
    await fixture.whenStable();

    expect(root.querySelector('[role=alert]')?.textContent).toContain('could not be reached');
  });
});
