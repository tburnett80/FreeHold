// Running the server: who may use it and how much.
import type { ServerAccessor } from '../accessors/server.ts';
import type { AdminAction, AdminUser, Limits, ServerOverview } from '../models.ts';

export interface ServerState {
  overview: ServerOverview;
  users: AdminUser[];
}

export interface AdminManager {
  load(): Promise<ServerState>;
  set(id: string, action: AdminAction): Promise<void>;
  /** Of one user, or without an id those of everyone who has none of their own. */
  setLimits(id: string | null, limits: Limits): Promise<void>;
}

export class DefaultAdminManager implements AdminManager {
  private readonly server: ServerAccessor;

  constructor(server: ServerAccessor) {
    this.server = server;
  }

  async load(): Promise<ServerState> {
    // One after the other: a caller who is not an admin is refused once.
    const overview = await this.server.overview();
    return { overview, users: await this.server.users() };
  }

  set(id: string, action: AdminAction): Promise<void> {
    return this.server.setUser(id, action);
  }

  setLimits(id: string | null, limits: Limits): Promise<void> {
    return this.server.setLimits(id, limits);
  }
}
