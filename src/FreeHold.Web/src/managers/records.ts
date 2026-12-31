// Contacts and calendar entries, to look at. Only their names are kept; one is asked for again when it is opened.
import { ServerError, type ServerAccessor } from '../accessors/server.ts';
import { text } from '../engines/bytes.ts';
import { title, type Entry } from '../engines/entries.ts';
import type { Vault } from '../engines/vault.ts';
import type { RecordKind, ServerRecord } from '../models.ts';

export interface EntrySummary {
  id: string;
  version: number;
  name: string;
  /** It cannot be opened, and why. */
  problem: string | null;
}

export interface RecordsManager {
  list(kind: RecordKind, report: (entries: EntrySummary[]) => void): Promise<void>;
  open(kind: RecordKind, entry: EntrySummary): Promise<{ entry: Entry; json: string }>;
}

export class DefaultRecordsManager implements RecordsManager {
  private readonly server: ServerAccessor;
  private readonly vault: Vault;

  /** Which list each kind's versions belong to. */
  private readonly lists = new Map<RecordKind, string>();

  constructor(server: ServerAccessor, vault: Vault) {
    this.server = server;
    this.vault = vault;
  }

  async list(kind: RecordKind, report: (entries: EntrySummary[]) => void, again = false): Promise<void> {
    const found = new Map<string, EntrySummary>();
    let list: string | null = null;
    let after = 0;
    try {
      for (;;) {
        const page = await this.server.records(kind, list, after, 500);
        for (const record of page.records) {
          if (this.vault.isDeleted(record, kind)) found.delete(record.id);
          else found.set(record.id, await this.summary(kind, record));
        }
        list = page.list;
        this.lists.set(kind, page.list);
        after = page.next;
        report([...found.values()].sort((a, b) => a.name.localeCompare(b.name)));
        if (!page.more || page.records.length === 0) return;
      }
    } catch (error) {
      if (again || !(error instanceof ServerError && error.code === 'list_reset')) throw error;
      return this.list(kind, report, true);
    }
  }

  async open(kind: RecordKind, entry: EntrySummary): Promise<{ entry: Entry; json: string }> {
    const page = await this.server.records(kind, this.lists.get(kind) ?? null, entry.version - 1, 1);
    const record = page.records[0];
    if (!record || record.id !== entry.id) throw new Error('This entry has changed. Refresh the list.');
    const content = await this.content(kind, record);
    return { entry: content, json: JSON.stringify(content, null, 2) };
  }

  private async content(kind: RecordKind, record: ServerRecord): Promise<Entry> {
    return JSON.parse(text(await this.vault.openRecord(record, kind))) as Entry;
  }

  private async summary(kind: RecordKind, record: ServerRecord): Promise<EntrySummary> {
    const { id, version } = record;
    try {
      return { id, version, name: title(kind, await this.content(kind, record)), problem: null };
    } catch (error) {
      return { id, version, name: 'Cannot be opened', problem: (error as Error).message };
    }
  }
}
