// As much of the browser's database as accessors/cache.ts uses. Node has none.

type Handler = (() => void) | null;
interface Row { key: unknown; value: unknown }
interface Data { rows: Map<unknown, Row>; next: number }

export function fakeIndexedDb(fail: { open?: boolean; write?: boolean } = {}): IDBFactory {
  const stores = new Map<string, Data>();
  let created = false;

  function transaction(_names: string[], mode: string) {
    const writes: (() => void)[] = [];
    let waiting = 0;
    const tx = { oncomplete: null as Handler, onabort: null as Handler, error: new Error('full'), objectStore };
    const settle = () => setTimeout(() => {
      if (waiting > 0 || mode !== 'readwrite') return;
      if (fail.write) return tx.onabort?.();
      for (const write of writes.splice(0)) write();
      tx.oncomplete?.();
    });
    const request = <T>(result: () => T) => {
      const asked = { result: undefined as T, onsuccess: null as Handler, onerror: null as Handler };
      waiting++;
      setTimeout(() => {
        asked.result = result();
        asked.onsuccess?.();
        waiting--;
        settle();
      });
      return asked;
    };
    function objectStore(name: string) {
      const data = stores.get(name)!;
      const named = (value: string) => [...data.rows.values()].filter((row) => (row.value as { name: string }).name === value);
      return {
        get: (key: unknown) => request(() => data.rows.get(key)?.value),
        add: (value: unknown) => writes.push(() => {
          const key = ++data.next;
          data.rows.set(key, { key, value });
        }),
        put: (value: unknown, key: unknown) => writes.push(() => data.rows.set(key, { key, value })),
        delete: (key: unknown) => writes.push(() => data.rows.delete(key)),
        index: () => ({
          getAll: (value: string) => request(() => named(value).map((row) => row.value)),
          getAllKeys: (value: string) => request(() => named(value).map((row) => row.key)),
        }),
      };
    }
    settle();
    return tx;
  }

  const database = {
    transaction,
    createObjectStore: (name: string) => {
      stores.set(name, { rows: new Map(), next: 0 });
      return { createIndex: () => {} };
    },
  };

  return {
    open: () => {
      const request = {
        result: database, error: new Error('refused'),
        onupgradeneeded: null as Handler, onsuccess: null as Handler, onerror: null as Handler,
      };
      setTimeout(() => {
        if (fail.open) return request.onerror?.();
        if (!created) request.onupgradeneeded?.();
        created = true;
        request.onsuccess?.();
      });
      return request;
    },
  } as unknown as IDBFactory;
}
