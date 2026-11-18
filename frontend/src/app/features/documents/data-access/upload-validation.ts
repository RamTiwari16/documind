/**
 * What the upload dialog checks before sending a file (A13). This is **usability only**: it saves a slow upload that is certain to be
 * refused. The server checks type (by content, not by name), size and everything else again (ADR-008), and its answer is what the
 * user is shown when the two disagree.
 */
export const MAX_UPLOAD_BYTES = 20 * 1024 * 1024;

const PDF_MAGIC = '%PDF-';

/** `null` when the file may be sent, otherwise a sentence for the user. The file name is part of the text and must be shown as text. */
export async function validatePdf(file: File): Promise<string | null> {
  if (file.size === 0) {
    return `“${file.name}” is empty.`;
  }

  if (file.size > MAX_UPLOAD_BYTES) {
    return `“${file.name}” is larger than 20 MB.`;
  }

  if (file.type !== 'application/pdf' && !file.name.toLowerCase().endsWith('.pdf')) {
    return `“${file.name}” is not a PDF.`;
  }

  return (await startsWithPdfMagic(file)) ? null : `“${file.name}” does not look like a PDF file.`;
}

async function startsWithPdfMagic(file: File): Promise<boolean> {
  try {
    return (await file.slice(0, PDF_MAGIC.length).text()) === PDF_MAGIC;
  } catch {
    // Not readable here (a revoked file handle, say): let the server decide.
    return true;
  }
}
