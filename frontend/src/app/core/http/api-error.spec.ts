import { HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { ApiError, messageOf, statusOf, toApiError } from './api-error';

function failure(
  status: number,
  error: unknown,
  headers: Record<string, string> = {},
): HttpErrorResponse {
  return new HttpErrorResponse({
    status,
    error,
    headers: new HttpHeaders(headers),
    url: '/api/secret-path?token=abc',
  });
}

describe('toApiError', () => {
  it('keeps the server detail, code and correlation id', () => {
    const error = toApiError(
      failure(409, {
        title: 'Conflict',
        detail: 'Another tab refreshed first.',
        code: 'Auth.RefreshConflict',
        correlationId: 'abc123',
      }),
    );

    expect(error).toBeInstanceOf(ApiError);
    expect(error.status).toBe(409);
    expect(error.code).toBe('Auth.RefreshConflict');
    expect(error.message).toBe('Another tab refreshed first.');
    expect(error.correlationId).toBe('abc123');
  });

  it('falls back to the title, then to words for the status, when there is no detail', () => {
    expect(toApiError(failure(404, { title: 'Not found' })).message).toBe('Not found');
    expect(toApiError(failure(404, null)).message).toBe('That was not found.');
    expect(toApiError(failure(418, null)).message).toBe('Something went wrong. Please try again.');
  });

  it('reads the correlation id from the header when the body has none', () => {
    expect(
      toApiError(failure(500, null, { 'X-Correlation-Id': 'from-header' })).correlationId,
    ).toBe('from-header');
  });

  it('treats status 0 as a network failure', () => {
    const error = toApiError(failure(0, new ProgressEvent('error')));

    expect(error.isNetworkFailure).toBe(true);
    expect(error.message).toContain('could not be reached');
  });

  it('keeps field errors from a validation problem', () => {
    const error = toApiError(
      failure(400, {
        detail: 'Invalid.',
        errors: { email: ['Required.'], password: ['Too short.', 7] },
      }),
    );

    expect(error.fieldErrors).toEqual({ email: ['Required.'], password: ['Too short.'] });
  });

  it.each([null, 'plain text', 42, ['x']])('does not trust a body that is %j', (body) => {
    const error = toApiError(failure(500, body));

    expect(error.code).toBeNull();
    expect(error.fieldErrors).toBeNull();
  });

  it('reads Retry-After seconds, caps them and ignores anything else', () => {
    expect(toApiError(failure(429, null, { 'Retry-After': '30' })).retryAfterSeconds).toBe(30);
    expect(toApiError(failure(429, null, { 'Retry-After': '99999' })).retryAfterSeconds).toBe(3600);
    expect(
      toApiError(failure(429, null, { 'Retry-After': 'Wed, 21 Oct 2026 07:28:00 GMT' }))
        .retryAfterSeconds,
    ).toBeNull();
    expect(toApiError(failure(429, null, { 'Retry-After': '-5' })).retryAfterSeconds).toBeNull();
    expect(toApiError(failure(429, null)).retryAfterSeconds).toBeNull();
  });

  it('never carries the request URL, headers or body (they could hold a token or a password)', () => {
    const error = toApiError(
      failure(500, { detail: 'Boom.' }, { Authorization: 'Bearer very-secret' }),
    );

    expect(JSON.stringify(error)).not.toContain('secret-path');
    expect(JSON.stringify(error)).not.toContain('very-secret');
    expect(error.message).not.toContain('token=abc');
  });
});

describe('statusOf', () => {
  it('reads the status of both error types and nothing else', () => {
    expect(statusOf(failure(401, null))).toBe(401);
    expect(statusOf(toApiError(failure(409, null)))).toBe(409);
    expect(statusOf(new Error('x'))).toBeNull();
    expect(statusOf('401')).toBeNull();
    expect(statusOf(null)).toBeNull();
  });
});

describe('messageOf', () => {
  it('uses the server message of an ApiError and a neutral sentence for anything else', () => {
    expect(messageOf(toApiError(failure(404, { detail: 'No such folder.' })))).toBe(
      'No such folder.',
    );
    expect(messageOf(new Error('stack trace words'))).toBe(
      'Something went wrong. Please try again.',
    );
    expect(messageOf('boom')).toBe('Something went wrong. Please try again.');
  });
});
