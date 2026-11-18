import { MAX_UPLOAD_BYTES, validatePdf } from './upload-validation';

const pdf = (name = 'report.pdf', body = '%PDF-1.7 content', type = 'application/pdf') =>
  new File([body], name, { type });

describe('validatePdf', () => {
  it('accepts a PDF', async () => {
    expect(await validatePdf(pdf())).toBeNull();
  });

  it('accepts a PDF whose browser-reported type is empty when the name says .pdf and the content is a PDF', async () => {
    expect(await validatePdf(pdf('Scan.PDF', '%PDF-1.4 x', ''))).toBeNull();
  });

  it('refuses an empty file', async () => {
    expect(await validatePdf(pdf('empty.pdf', ''))).toBe('“empty.pdf” is empty.');
  });

  it('refuses a file over 20 MB without reading it', async () => {
    const big = pdf('big.pdf');
    Object.defineProperty(big, 'size', { value: MAX_UPLOAD_BYTES + 1 });
    const slice = vi.spyOn(big, 'slice');

    expect(await validatePdf(big)).toBe('“big.pdf” is larger than 20 MB.');
    expect(slice).not.toHaveBeenCalled();
  });

  it('accepts a file of exactly 20 MB', async () => {
    const exact = pdf('exact.pdf');
    Object.defineProperty(exact, 'size', { value: MAX_UPLOAD_BYTES });

    expect(await validatePdf(exact)).toBeNull();
  });

  it.each([
    ['notes.txt', 'text/plain'],
    ['photo.png', 'image/png'],
    ['archive.zip', ''],
  ])('refuses %s (%s)', async (name, type) => {
    expect(await validatePdf(pdf(name, '%PDF-1.4', type))).toBe(`“${name}” is not a PDF.`);
  });

  it('refuses a file named .pdf whose content is not a PDF', async () => {
    expect(await validatePdf(pdf('fake.pdf', 'MZ this is a program'))).toBe(
      '“fake.pdf” does not look like a PDF file.',
    );
  });

  it('keeps a hostile file name inside the message as plain text', async () => {
    const name = '<img src=x onerror=alert(1)>.txt';

    expect(await validatePdf(pdf(name, 'x', 'text/plain'))).toBe(`“${name}” is not a PDF.`);
  });

  it('leaves the decision to the server when the content cannot be read', async () => {
    const unreadable = pdf('x.pdf');
    vi.spyOn(unreadable, 'slice').mockImplementation(() => {
      throw new Error('revoked');
    });

    expect(await validatePdf(unreadable)).toBeNull();
  });
});
