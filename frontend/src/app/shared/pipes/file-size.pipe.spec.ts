import { FileSizePipe, formatFileSize } from './file-size.pipe';

describe('formatFileSize', () => {
  it.each([
    [0, '0 B'],
    [1, '1 B'],
    [1023, '1023 B'],
    [1024, '1 KB'],
    [1536, '1.5 KB'],
    [20 * 1024 * 1024, '20 MB'],
    [1024 * 1024 * 1.25, '1.3 MB'],
    [150 * 1024, '150 KB'],
    [5 * 1024 ** 3, '5 GB'],
    [5000 * 1024 ** 3, '5000 GB'],
  ])('shows %d bytes as %s', (bytes, text) => {
    expect(formatFileSize(bytes)).toBe(text);
  });

  it.each([-1, NaN, Infinity, null, undefined])('shows a dash for %s', (value) => {
    expect(formatFileSize(value)).toBe('-');
  });

  it('is available as a pipe', () => {
    expect(new FileSizePipe().transform(2048)).toBe('2 KB');
  });
});
