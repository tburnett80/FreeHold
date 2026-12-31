import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { runInThisContext } from 'node:vm';
import { beforeAll, describe, expect, it } from 'vitest';
import { utf8 } from '../src/engines/bytes.ts';

type Listener = (event: object) => void;

// The worker is a plain script, so it is run here with a stand-in for the browser's "self".
const listeners: Record<string, Listener> = {};
const claimed: string[] = [];
let answers: object[] = [];

const client = {
  id: 'page',
  postMessage: (_message: object, ports: MessagePort[]) => {
    const port = ports[0];
    const queue = [...answers];
    port.onmessage = ({ data }) => {
      if (data === 'cancel') port.close();
      else port.postMessage(queue.shift());
    };
  },
};

beforeAll(() => {
  const self = {
    addEventListener: (name: string, listener: Listener) => (listeners[name] = listener),
    skipWaiting: () => claimed.push('skip'),
    clients: { claim: () => claimed.push('claim'), get: async (id: string) => (id === 'page' ? client : undefined) },
    location: { origin: 'https://files.test' },
  };
  const filename = resolve(import.meta.dirname, '../public/sw.js');
  const run = runInThisContext(`(function (self) {${readFileSync(filename, 'utf8')}\n})`, { filename }) as
    (self: object) => void;
  run(self);
});

function say(data: object) {
  const replies: unknown[] = [];
  listeners.message({ data, source: { id: 'page' }, ports: [{ postMessage: (reply: unknown) => replies.push(reply) }] });
  return replies;
}

async function get(path: string, range?: string): Promise<Response | undefined> {
  let answer: Promise<Response> | undefined;
  listeners.fetch({
    request: new Request(`https://files.test${path}`, { headers: range ? { Range: range } : {} }),
    respondWith: (response: Promise<Response>) => (answer = response),
  });
  return answer;
}

describe('service worker', () => {
  it('InstallAndActivate_TakeOverAtOnce', () => {
    listeners.install({});
    listeners.activate({ waitUntil: () => {} });

    expect(claimed).toEqual(['skip', 'claim']);
  });

  it('fetch_OtherAddresses_AreLeftAlone', async () => {
    expect(await get('/api/v1/files')).toBeUndefined();
    expect((await get('/app/stream/unknown/x'))!.status).toBe(404);
  });

  it('Attachment_IsSavedUnderItsName', async () => {
    expect(say({ type: 'job', id: 'a', name: "it's (1).txt", contentType: 'text/html', size: 2, attachment: true }))
      .toEqual(['ok']);
    answers = [{ chunk: utf8('hi') }, { done: true }];

    const response = (await get('/app/stream/a/x'))!;

    expect(await response.text()).toBe('hi');
    expect(response.headers.get('Content-Type')).toBe('application/octet-stream');
    expect(response.headers.get('Content-Disposition')).toBe("attachment; filename*=UTF-8''it%27s%20%281%29.txt");
    expect(response.headers.get('Content-Length')).toBe('2');
  });

  it.each([
    [undefined, 200, null, '10'], ['bytes=2-4', 206, 'bytes 2-4/10', '3'], ['bytes=7-', 206, 'bytes 7-9/10', '3'],
    ['bytes=-4', 206, 'bytes 6-9/10', '4'], ['bytes=-', 200, null, '10'], ['bytes=12-', 416, 'bytes */10', null],
  ])('Player_Range%s_Answers%i', async (range, status, contentRange, length) => {
    say({ type: 'job', id: 'v', name: 'v.mp4', contentType: 'video/mp4', size: 10, attachment: false });
    answers = [{ done: true }];

    const response = (await get('/app/stream/v/v.mp4', range))!;

    expect(response.status).toBe(status);
    expect(response.headers.get('Content-Range')).toBe(contentRange);
    expect(response.headers.get('Content-Length')).toBe(length);
    await response.body?.cancel();
  });

  it('PageReportsAFailure_TheDownloadFails', async () => {
    say({ type: 'job', id: 'b', name: 'b', contentType: 'x/y', size: null, attachment: true });
    answers = [{ error: 'broken' }];

    const response = (await get('/app/stream/b/b'))!;

    await expect(response.text()).rejects.toThrow('broken');
  });

  it('Forget_RemovesTheJob_AndPingIsAnswered', async () => {
    say({ type: 'job', id: 'c', name: 'c', contentType: 'x/y', size: 1, attachment: true });
    say({ type: 'forget', id: 'c' });

    expect(say({ type: 'ping' })).toEqual(['ok']);
    expect((await get('/app/stream/c/c'))!.status).toBe(404);
  });
});
