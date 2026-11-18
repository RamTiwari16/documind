import {
  Directive,
  EmbeddedViewRef,
  TemplateRef,
  ViewContainerRef,
  effect,
  inject,
  input,
} from '@angular/core';
import type { Role } from '../api/models';
import { CURRENT_ROLE } from '../auth/current-role';

/**
 * `<a *appHasRole="'Admin'">…</a>` or `*appHasRole="['Admin', 'Manager']"`: shows the element only to those roles.
 *
 * This is **usability, not security** (spec 14): it spares a user a button that would only answer 403. Anybody can bring the element
 * back in the browser's tools, and the server checks every call regardless. Never put a secret inside one.
 */
@Directive({ selector: '[appHasRole]' })
export class HasRoleDirective {
  readonly appHasRole = input.required<Role | readonly Role[]>();

  private readonly role = inject(CURRENT_ROLE);
  private readonly template = inject<TemplateRef<unknown>>(TemplateRef);
  private readonly container = inject(ViewContainerRef);
  private view: EmbeddedViewRef<unknown> | null = null;

  constructor() {
    effect(() => {
      const wanted = this.appHasRole();
      const roles = typeof wanted === 'string' ? [wanted] : wanted;
      const current = this.role();
      const allowed = current !== null && roles.includes(current);

      if (allowed && this.view === null) {
        this.view = this.container.createEmbeddedView(this.template);
      } else if (!allowed && this.view !== null) {
        this.container.clear();
        this.view = null;
      }
    });
  }
}
