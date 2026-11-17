import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { catchError, throwError } from 'rxjs';
import { toApiError } from './api-error';
import { isSameOriginApiUrl } from './api-url';

/** Turns a failed API call into an `ApiError` (server message, code, correlation id; never the request). Runs outside the auth interceptor. */
export const errorInterceptor: HttpInterceptorFn = (request, next) =>
  isSameOriginApiUrl(request.url)
    ? next(request).pipe(
        catchError((error: unknown) =>
          throwError(() => (error instanceof HttpErrorResponse ? toApiError(error) : error)),
        ),
      )
    : next(request);
