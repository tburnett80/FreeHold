import { drawFirstPage, loadPdfJs } from './pdfPage.ts';

/** Makes a picture the browser can show out of one it may not know, such as an iPhone's HEIC. */
export interface PictureAccessor {
  viewable(picture: Blob): Promise<Blob>;
  /** A small JPEG of a picture, video or PDF, or null when the browser cannot read it. */
  thumbnail(file: Blob, contentType: string): Promise<Uint8Array<ArrayBuffer> | null>;
}

/** The short side, as the iPhone app's pictures are. */
const SIDE = 320;
const QUALITY = 0.7;
/** The most the server takes. */
const MAX_BYTES = 256 * 1024;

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

  async thumbnail(file: Blob, contentType: string): Promise<Uint8Array<ArrayBuffer> | null> {
    try {
      if (contentType.startsWith('video/')) return await this.frame(file);
      if (contentType === 'application/pdf') return await jpegOf(await drawFirstPage(file, SIDE, loadPdfJs, document));
      if (!contentType.startsWith('image/')) return null;
      const bitmap = await createImageBitmap(/hei[cf]/.test(contentType) ? await this.viewable(file) : file);
      try {
        return await small(bitmap, bitmap.width, bitmap.height);
      } finally {
        bitmap.close();
      }
    } catch {
      // A file without a small picture is still backed up.
      return null;
    }
  }

  private async frame(file: Blob): Promise<Uint8Array<ArrayBuffer> | null> {
    const video = document.createElement('video');
    const url = URL.createObjectURL(file);
    try {
      video.muted = true;
      video.preload = 'auto';
      await new Promise<void>((resolve, reject) => {
        video.onloadeddata = () => resolve();
        video.onerror = () => reject(new Error('This video cannot be read.'));
        setTimeout(() => reject(new Error('This video cannot be read.')), 10_000);
        video.src = url;
      });
      return await small(video, video.videoWidth, video.videoHeight);
    } finally {
      video.removeAttribute('src');
      URL.revokeObjectURL(url);
    }
  }
}

async function small(source: CanvasImageSource, width: number, height: number): Promise<Uint8Array<ArrayBuffer> | null> {
  const scale = Math.min(1, SIDE / Math.min(width, height), (SIDE * 4) / Math.max(width, height));
  const canvas = document.createElement('canvas');
  canvas.width = Math.max(1, Math.round(width * scale));
  canvas.height = Math.max(1, Math.round(height * scale));
  canvas.getContext('2d')!.drawImage(source, 0, 0, canvas.width, canvas.height);
  return jpegOf(canvas);
}

async function jpegOf(canvas: HTMLCanvasElement): Promise<Uint8Array<ArrayBuffer> | null> {
  const jpeg = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, 'image/jpeg', QUALITY));
  return jpeg && jpeg.size <= MAX_BYTES ? new Uint8Array(await jpeg.arrayBuffer()) : null;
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
