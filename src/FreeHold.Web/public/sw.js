// Turns what the page decrypts into something the browser can download or play as it arrives. It holds no key and no
// token: it asks the page that made a job for each piece.
'use strict';

const jobs = new Map();

self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', (event) => event.waitUntil(self.clients.claim()));

self.addEventListener('message', (event) => {
  const { type, id, ...job } = event.data;
  if (type === 'job') jobs.set(id, { ...job, client: event.source.id });
  if (type === 'forget') jobs.delete(id);
  event.ports[0]?.postMessage('ok');
});

self.addEventListener('fetch', (event) => {
  const url = new URL(event.request.url);
  if (url.origin !== self.location.origin || !url.pathname.startsWith('/app/stream/')) return;
  event.respondWith(answer(event.request, url.pathname.split('/')[3]));
});

async function answer(request, id) {
  const job = jobs.get(id);
  const client = job && (await self.clients.get(job.client));
  if (!client) return new Response('Gone', { status: 404 });

  const headers = new Headers({
    'Content-Type': job.attachment ? 'application/octet-stream' : job.contentType,
    'X-Content-Type-Options': 'nosniff',
    'Cache-Control': 'no-store',
  });
  if (job.attachment) {
    headers.set('Content-Disposition', `attachment; filename*=UTF-8''${encodeName(job.name)}`);
    if (job.size !== null) headers.set('Content-Length', String(job.size));
    return new Response(body(client, id), { headers });
  }

  // Video and audio players ask for parts, to start quickly and to jump around.
  const asked = /^bytes=(\d*)-(\d*)$/.exec(request.headers.get('Range') ?? '');
  headers.set('Accept-Ranges', 'bytes');
  if (!asked || (!asked[1] && !asked[2])) {
    headers.set('Content-Length', String(job.size));
    return new Response(body(client, id), { headers });
  }
  const start = asked[1] ? Number(asked[1]) : Math.max(0, job.size - Number(asked[2]));
  const end = asked[1] && asked[2] ? Math.min(Number(asked[2]), job.size - 1) : job.size - 1;
  if (start > end) {
    return new Response(null, { status: 416, headers: { 'Content-Range': `bytes */${job.size}` } });
  }
  headers.set('Content-Range', `bytes ${start}-${end}/${job.size}`);
  headers.set('Content-Length', String(end - start + 1));
  return new Response(body(client, id, { start, end }), { status: 206, headers });
}

function encodeName(name) {
  return encodeURIComponent(name).replace(/['()*]/g, (c) => `%${c.charCodeAt(0).toString(16).toUpperCase()}`);
}

function body(client, id, range) {
  const channel = new MessageChannel();
  const port = channel.port1;
  client.postMessage({ type: 'open', id, range }, [channel.port2]);
  return new ReadableStream({
    pull: (controller) =>
      new Promise((resolve) => {
        port.onmessage = ({ data }) => {
          if (data.chunk) controller.enqueue(data.chunk);
          else {
            if (data.done) controller.close();
            else controller.error(new Error(data.error));
            port.close();
          }
          resolve();
        };
        port.postMessage('pull');
      }),
    cancel: () => {
      port.postMessage('cancel');
      port.close();
    },
  });
}
