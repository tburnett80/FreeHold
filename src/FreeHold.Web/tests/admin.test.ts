import { describe, expect, it, vi } from 'vitest';
import type { ServerAccessor } from '../src/accessors/server.ts';
import {
  actionFor, formLimit, known, limitForm, person, removalWarning, waiting,
} from '../src/engines/admin.ts';
import { DefaultAdminManager } from '../src/managers/admin.ts';
import type { AdminUser } from '../src/models.ts';

const user = (more: Partial<AdminUser> = {}): AdminUser => ({
  id: '0123456789abcdef', name: 'Ada', email: 'ada@example.test', status: 'approved', isAdmin: false,
  encrypted: false, files: 0, usedBytes: 0, storageLimitBytes: null, fileLimitBytes: null, eraseAt: null, ...more,
});

describe('admin rules', () => {
  it.each([
    [{}, 'Ada'],
    [{ name: null }, 'ada@example.test'],
    [{ name: null, email: null }, 'User 01234567'],
  ])('person_%j_IsCalled%s', (more, name) => {
    expect(person(user(more))).toBe(name);
  });

  it('users_Waiting_AreListedApart', () => {
    const all = [user({ id: 'a', status: 'pending' }), user({ id: 'b' }), user({ id: 'c', status: 'removed' })];

    expect(waiting(all).map((each) => each.id)).toEqual(['a']);
    expect(known(all).map((each) => each.id)).toEqual(['b', 'c']);
  });

  it.each([
    ['approved', false, 'remove'],
    ['approved', true, null],
    ['declined', false, 'approve'],
    ['removed', false, 'approve'],
  ] as const)('actionFor_%sAdmin%s_Offers%s', (status, isAdmin, action) => {
    expect(actionFor(user({ status, isAdmin }))).toBe(action);
  });

  it('removalWarning_Always_SaysTheFilesAreOutOfReach', () => {
    const warning = removalWarning(30);

    expect(warning).toContain('cannot download their files, contacts or calendar');
    expect(warning).toContain('After 30 days all of it is erased for good.');
    expect(warning).toContain('Approving them again before then gives it back.');
  });

  it.each([null, -1, 0, 10, 1_000_000_001])('limit_%s_SavedUnchanged_IsTheSame', (limit) => {
    const { choice, gigabytes } = limitForm(limit);

    expect(formLimit(choice, gigabytes)).toBe(limit);
  });

  it.each([null, undefined, -1, Number.NaN])('formLimit_SizeOf%s_AsksForASize', (gigabytes) => {
    expect(() => formLimit('set', gigabytes)).toThrow('Enter a size in GB.');
  });
});

describe('admin manager', () => {
  it('load_Always_GivesTheOverviewAndTheUsers', async () => {
    const server = { overview: async () => ({ files: 1 }), users: async () => [user()] };

    const state = await new DefaultAdminManager(server as unknown as ServerAccessor).load();

    expect(state).toEqual({ overview: { files: 1 }, users: [user()] });
  });

  it('load_Refused_AsksNothingMore', async () => {
    const users = vi.fn();
    const server = { overview: async () => { throw new Error('refused'); }, users };

    await expect(new DefaultAdminManager(server as unknown as ServerAccessor).load()).rejects.toThrow('refused');
    expect(users).not.toHaveBeenCalled();
  });

  it('changes_Made_GoToTheServer', async () => {
    const server = { setUser: vi.fn(), setLimits: vi.fn() };
    const manager = new DefaultAdminManager(server as unknown as ServerAccessor);
    const limits = { storageLimitBytes: 1, fileLimitBytes: -1 };

    await manager.set('u', 'decline');
    await manager.setLimits(null, limits);

    expect(server.setUser).toHaveBeenCalledWith('u', 'decline');
    expect(server.setLimits).toHaveBeenCalledWith(null, limits);
  });
});
