// What the Admin page shows and offers. The server decides what is allowed; nothing here does.
import type { AdminAction, AdminUser } from '../models.ts';

export type LimitChoice = 'default' | 'off' | 'set';

const gigabyte = 2 ** 30;

export const person = (user: AdminUser): string => user.name || user.email || `User ${user.id.slice(0, 8)}`;

export const waiting = (users: AdminUser[]): AdminUser[] => users.filter((user) => user.status === 'pending');

export const known = (users: AdminUser[]): AdminUser[] => users.filter((user) => user.status !== 'pending');

/** What can be done about someone already answered. Admins cannot be removed here: the settings name them. */
export function actionFor(user: AdminUser): AdminAction | null {
  if (user.status !== 'approved') return 'approve';
  return user.isAdmin ? null : 'remove';
}

export const removalWarning = (days: number): string =>
  'They lose access at once and cannot download their files, contacts or calendar from this server any more. '
  + `After ${days} days all of it is erased for good. Approving them again before then gives it back.`;

/** A stored limit as the form shows it. Not rounded, so that saving it unchanged gives back the same bytes. */
export function limitForm(limit: number | null): { choice: LimitChoice; gigabytes: number | null } {
  if (limit === null) return { choice: 'default', gigabytes: null };
  if (limit < 0) return { choice: 'off', gigabytes: null };
  return { choice: 'set', gigabytes: limit / gigabyte };
}

/** The limit to store: null for the default, -1 for none. */
export function formLimit(choice: LimitChoice, gigabytes: number | null | undefined): number | null {
  if (choice === 'default') return null;
  if (choice === 'off') return -1;
  if (typeof gigabytes !== 'number' || !(gigabytes >= 0)) throw new Error('Enter a size in GB.');
  return Math.round(gigabytes * gigabyte);
}
