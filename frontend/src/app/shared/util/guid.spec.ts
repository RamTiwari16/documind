import { isGuid } from './guid';

describe('isGuid', () => {
  it.each(['3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10', '3F2C9A1E-5B7D-4C1A-9D0E-2A6B8C4D7E10'])(
    'accepts %s',
    (value) => {
      expect(isGuid(value)).toBe(true);
    },
  );

  it.each([
    '',
    '..%2F..%2Fadmin%2Fusers%3F',
    '../../admin',
    '3f2c9a1e5b7d4c1a9d0e2a6b8c4d7e10',
    '3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10/extra',
    '3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e1',
    ' 3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10',
    '3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10\n',
    '{3f2c9a1e-5b7d-4c1a-9d0e-2a6b8c4d7e10}',
    null,
    undefined,
  ])('refuses %j', (value) => {
    expect(isGuid(value)).toBe(false);
  });
});
