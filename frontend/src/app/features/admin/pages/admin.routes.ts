import { Routes } from '@angular/router';
import { AuditPage } from './audit.page';
import { PermissionsPage } from './permissions.page';
import { UsersPage } from './users.page';

/**
 * The admin area. It is loaded only after the role guard on `/admin` (canMatch) said yes, so a Viewer never downloads it; and every call
 * these pages make is Admin-only on the server, which is what actually stops anybody.
 */
export const ADMIN_ROUTES: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'users' },
  { path: 'users', component: UsersPage, title: 'Users · DocuMind' },
  { path: 'permissions', component: PermissionsPage, title: 'Permissions · DocuMind' },
  { path: 'audit', component: AuditPage, title: 'Audit log · DocuMind' },
];
