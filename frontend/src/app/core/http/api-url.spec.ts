import { isAuthEndpoint, isSameOriginApiUrl } from './api-url';

const BASE = 'https://app.example';

describe('isSameOriginApiUrl', () => {
  it.each([
    '/api/me',
    '/api/folders/1/documents?page=2',
    'https://app.example/api/me',
    '/api/auth/login',
  ])('accepts %s', (url) => {
    expect(isSameOriginApiUrl(url, BASE)).toBe(true);
  });

  it.each([
    'https://evil.test/api/me',
    '//evil.test/api/me',
    '\\\\evil.test/api/me',
    '/\\evil.test/api/me',
    'http://app.example/api/me', // another scheme is another origin
    'https://app.example.evil.test/api/me',
    'https://app.example@evil.test/api/me',
    '/apix',
    '/api',
    '/other/api/me',
    '/api/../secret',
    'javascript:alert(1)',
    'data:text/plain,hi',
    '',
  ])('refuses %s', (url) => {
    expect(isSameOriginApiUrl(url, BASE)).toBe(false);
  });
});

describe('isAuthEndpoint', () => {
  it.each(['/api/auth/login', '/api/auth/refresh', '/api/auth/logout', '/api/auth/login?x=1'])(
    'knows %s',
    (url) => {
      expect(isAuthEndpoint(url, BASE)).toBe(true);
    },
  );

  it.each(['/api/me', '/api/auth/loginx', '/api/auth', 'https://evil.test/api/auth/login'])(
    'does not know %s',
    (url) => {
      expect(isAuthEndpoint(url, BASE)).toBe(false);
    },
  );
});
