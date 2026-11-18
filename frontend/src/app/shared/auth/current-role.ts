import { InjectionToken, Signal } from '@angular/core';
import type { Role } from '../api/models';

/**
 * The signed-in user's role, or null. `shared/` may not import `core/` (spec 4.4, lint-enforced), so the `has-role` directive reads the
 * role through this token and the app provides it from the auth session (`app.config.ts`). UI only: the server decides what a role may do.
 */
export const CURRENT_ROLE = new InjectionToken<Signal<Role | null>>('CURRENT_ROLE');
