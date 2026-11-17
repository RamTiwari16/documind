import { HttpErrorResponse } from '@angular/common/http';
import type { ApiProblem } from '../../shared/api/models';

/**
 * What the client keeps of a failed API call. It carries the server's own words (`detail`, which the API writes for people) and the
 * stable `code`, plus the correlation id to quote when reporting a problem. It never carries the request (no URL, no body, no
 * headers): a message that reaches the screen or a log cannot leak a password or a token (A16).
 */
export class ApiError extends Error {
  constructor(
    readonly status: number,
    readonly code: string | null,
    message: string,
    readonly correlationId: string | null,
    readonly fieldErrors: Readonly<Record<string, readonly string[]>> | null,
    readonly retryAfterSeconds: number | null,
  ) {
    super(message);
    this.name = 'ApiError';
  }

  get isNetworkFailure(): boolean {
    return this.status === 0;
  }
}

const FALLBACK_BY_STATUS: Readonly<Record<number, string>> = {
  0: 'The server could not be reached. Check your connection and try again.',
  400: 'The request was not valid.',
  401: 'Your session has ended. Please sign in again.',
  403: 'You do not have permission to do that.',
  404: 'That was not found.',
  409: 'That conflicts with a change made elsewhere. Reload and try again.',
  413: 'That is too large.',
  429: 'Too many requests. Please wait a moment and try again.',
  502: 'The service is not available right now. Please try again shortly.',
};

export function toApiError(error: HttpErrorResponse): ApiError {
  const body = isProblem(error.error) ? error.error : null;
  const message =
    nonEmpty(body?.detail) ??
    nonEmpty(body?.title) ??
    FALLBACK_BY_STATUS[error.status] ??
    'Something went wrong. Please try again.';

  return new ApiError(
    error.status,
    nonEmpty(body?.code),
    message,
    nonEmpty(body?.correlationId) ?? nonEmpty(error.headers?.get('X-Correlation-Id')),
    fieldErrorsOf(body),
    retryAfter(error),
  );
}

/** True for both the raw `HttpErrorResponse` and the `ApiError` made from it (the error interceptor runs outside the auth one). */
export function statusOf(error: unknown): number | null {
  if (error instanceof ApiError || error instanceof HttpErrorResponse) {
    return error.status;
  }

  return null;
}

function isProblem(value: unknown): value is ApiProblem {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function nonEmpty(value: string | null | undefined): string | null {
  return typeof value === 'string' && value.trim().length > 0 ? value : null;
}

function fieldErrorsOf(body: ApiProblem | null): Record<string, string[]> | null {
  const raw: unknown = body?.errors;
  if (typeof raw !== 'object' || raw === null) {
    return null;
  }

  const result: Record<string, string[]> = {};
  for (const [field, messages] of Object.entries(raw)) {
    if (Array.isArray(messages)) {
      result[field] = messages.filter((m): m is string => typeof m === 'string');
    }
  }

  return Object.keys(result).length > 0 ? result : null;
}

function retryAfter(error: HttpErrorResponse): number | null {
  const header = error.headers?.get('Retry-After');
  if (header === null || header === undefined || !/^\d{1,5}$/.test(header.trim())) {
    return null;
  }

  return Math.min(Number(header), 3600);
}

/** The words to show a person for any failure: the server's message for an ApiError, a neutral sentence for anything else. */
export function messageOf(error: unknown): string {
  return error instanceof ApiError ? error.message : 'Something went wrong. Please try again.';
}
