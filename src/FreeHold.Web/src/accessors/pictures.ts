/** Makes a picture the browser can show out of one it may not know, such as an iPhone's HEIC. */
export interface PictureAccessor {
  viewable(picture: Blob): Promise<Blob>;
}

export class BrowserPictureAccessor implements PictureAccessor {
  async viewable(picture: Blob): Promise<Blob> {
    try {
      // Safari reads HEIC itself.
      (await createImageBitmap(picture)).close();
      return picture;
    } catch {
      return decode(await picture.arrayBuffer());
    }
  }
}

function decode(bytes: ArrayBuffer): Promise<Blob> {
  const worker = new Worker('/app/heic-worker.js', { type: 'module' });
  return new Promise<Blob>((resolve, reject) => {
    worker.onmessage = ({ data }: MessageEvent<{ picture?: Blob; error?: string }>) =>
      data.picture ? resolve(data.picture) : reject(new Error('This picture cannot be shown. Download it instead.'));
    worker.onerror = () => reject(new Error('This picture cannot be shown. Download it instead.'));
    worker.postMessage(bytes, [bytes]);
  }).finally(() => worker.terminate());
}
