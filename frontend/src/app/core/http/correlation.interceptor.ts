import { HttpInterceptorFn } from '@angular/common/http';
import { isSameOriginApiUrl } from './api-url';

export const CORRELATION_HEADER = 'X-Correlation-Id';

/**
 * Gives each API call an id the server logs and audits, so a problem a user reports can be found (spec 4.4). The API accepts 1 to 64
 * letters, digits, `.`, `_` and `-`; a UUID fits. A replayed request keeps its id, so both attempts read as one.
 */
export const correlationInterceptor: HttpInterceptorFn = (request, next) =>
  isSameOriginApiUrl(request.url) && !request.headers.has(CORRELATION_HEADER)
    ? next(request.clone({ setHeaders: { [CORRELATION_HEADER]: crypto.randomUUID() } }))
    : next(request);
