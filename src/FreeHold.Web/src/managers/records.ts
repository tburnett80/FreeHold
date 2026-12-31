// Contacts and calendar entries, to look at, and contacts to change. Only their names are kept; one is asked for again
// when it is opened.
import { sha256 } from '@noble/hashes/sha2.js';
import type { OutputAccessor } from '../accessors/output.ts';
import { ServerError, type ServerAccessor } from '../accessors/server.ts';
import { payloadOf } from '../engines/age.ts';
import { text, toHex, utf8 } from '../engines/bytes.ts';
import { contactFile } from '../engines/contact.ts';
import { title, type Entry } from '../engines/entries.ts';
import { sealBytes } from '../engines/seal.ts';
import { recordCode, type Vault } from '../engines/vault.ts';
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
  /** Saves the entry's JSON file. */
  download(entry: EntrySummary, json: string): Promise<void>;
  /** Puts the content of a changed file in a contact's place. The server keeps the version it replaces. */
  replaceContact(entry: EntrySummary, file: Uint8Array): Promise<void>;
}

export class DefaultRecordsManager implements RecordsManager {
  private readonly server: ServerAccessor;
  private readonly vault: Vault;
  private readonly output: OutputAccessor;
  private readonly now: () => number;

  /** Which list each kind's versions belong to. */
  private readonly lists = new Map<RecordKind, string>();

  constructor(server: ServerAccessor, vault: Vault, output: OutputAccessor, now: () => number = Date.now) {
    this.server = server;
    this.vault = vault;
    this.output = output;
    this.now = now;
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

  download(entry: EntrySummary, json: string): Promise<void> {
    const bytes = utf8(json);
    const name = `${entry.name.replace(/[/\\:*?"<>|]/g, '_')}.json`;
    return this.output.save(name, 'application/json', bytes.length, () => new Blob([bytes]).stream());
  }

  async replaceContact(entry: EntrySummary, file: Uint8Array): Promise<void> {
    const content = contactFile(file);
    // Changed meanwhile, by a phone, is not overwritten unseen.
    const page = await this.server.records('contacts', this.lists.get('contacts') ?? null, entry.version - 1, 1);
    const current = page.records[0];
    if (!current || current.id !== entry.id || current.version !== entry.version) {
      throw new Error('This contact has changed. Refresh the list and try again.');
    }
    // Whole seconds, as the code covers.
    const editedAt = new Date(Math.floor(this.now() / 1000) * 1000).toISOString().replace('.000Z', 'Z');
    const identity = this.vault.identity;
    if (!identity) {
      await this.server.putRecord('contacts', entry.id, { content, editedAt, contentSha256: toHex(sha256(content)) });
      return;
    }
    const sealed = await sealBytes(content, identity.publicKey);
    await this.server.putRecord('contacts', entry.id, {
      content: sealed, editedAt, key: identity.publicKey,
      code: recordCode(identity, 'contacts', entry.id, editedAt, sha256(payloadOf(sealed))),
    });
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
