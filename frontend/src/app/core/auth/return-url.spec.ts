import { safeReturnUrl } from './return-url';

describe('safeReturnUrl', () => {
  it.each(['/', '/chat', '/chat/3f2c?x=1#top', '/folders/abc/documents', '/admin/users?page=2'])(
    'keeps the in-app path %s',
    (url) => {
      expect(safeReturnUrl(url, '/home')).toBe(url);
    },
  );

  it.each([
    '//evil.test',
    '//evil.test/path',
    '/\\evil.test',
    '\\evil.test',
    '\\\\evil.test',
    'https://evil.test',
    'http://evil.test/',
    'javascript:alert(1)',
    'data:text/html,hi',
    'evil.test/path',
    'chat',
    '/\t/evil.test',
    '/\n/evil.test',
    '/\r/evil.test',
    '/chat\u0000',
    '/login',
    '/login?returnUrl=/chat',
    '/login/',
    '',
    '/' + 'a'.repeat(3000),
  ])('falls back for %j', (url) => {
    expect(safeReturnUrl(url, '/home')).toBe('/home');
  });

  it.each([null, undefined, 42, {}, ['/chat'], true])(
    'falls back for the non-string %j',
    (value) => {
      expect(safeReturnUrl(value, '/home')).toBe('/home');
    },
  );

  it('defaults the fallback to the root', () => {
    expect(safeReturnUrl('//evil.test')).toBe('/');
  });

  it('does not treat a path that merely starts with the word login as the login page', () => {
    expect(safeReturnUrl('/loginhelp')).toBe('/loginhelp');
  });
});
