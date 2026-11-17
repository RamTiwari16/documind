import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { Role } from '../api/models';
import { CURRENT_ROLE } from '../auth/current-role';
import { HasRoleDirective } from './has-role.directive';

@Component({
  imports: [HasRoleDirective],
  template: `
    <p id="admin" *appHasRole="'Admin'">admin only</p>
    <p id="staff" *appHasRole="['Admin', 'Manager']">staff</p>
  `,
})
class Host {}

function render(role: Role | null) {
  const current = signal<Role | null>(role);
  TestBed.configureTestingModule({
    providers: [{ provide: CURRENT_ROLE, useValue: current.asReadonly() }],
  });
  const fixture = TestBed.createComponent(Host);
  fixture.detectChanges();
  const root = fixture.nativeElement as HTMLElement;
  return {
    current,
    fixture,
    shows: (id: string) => root.querySelector(`#${id}`) !== null,
  };
}

describe('HasRoleDirective', () => {
  it('shows an admin-only element to an Admin', () => {
    const { shows } = render('Admin');

    expect(shows('admin')).toBe(true);
    expect(shows('staff')).toBe(true);
  });

  it('shows a staff element to a Manager but not an admin-only one', () => {
    const { shows } = render('Manager');

    expect(shows('admin')).toBe(false);
    expect(shows('staff')).toBe(true);
  });

  it('hides both from a Viewer', () => {
    const { shows } = render('Viewer');

    expect(shows('admin')).toBe(false);
    expect(shows('staff')).toBe(false);
  });

  it('hides everything while nobody is signed in', () => {
    const { shows } = render(null);

    expect(shows('admin')).toBe(false);
    expect(shows('staff')).toBe(false);
  });

  it('follows the role when it changes (sign-out, a role change), without a reload', async () => {
    const { current, fixture, shows } = render('Admin');
    expect(shows('admin')).toBe(true);

    current.set('Viewer');
    await fixture.whenStable();
    expect(shows('admin')).toBe(false);

    current.set('Admin');
    await fixture.whenStable();
    expect(shows('admin')).toBe(true);
  });
});
