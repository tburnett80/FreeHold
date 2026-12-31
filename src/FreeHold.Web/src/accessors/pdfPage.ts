// Draws a PDF's first page with PDF.js, which is loaded only when a PDF is met. Only the page is drawn: nothing in the
// file is run.
import type * as PdfJs from 'pdfjs-dist';

export type LoadPdfJs = () => Promise<typeof PdfJs>;

/** A page that takes longer than this is given up. */
const TIMEOUT = 20_000;
/** What PDF.js reads besides its own code. The build copies it here. */
const VENDOR = '/app/vendor/pdfjs';

export const loadPdfJs: LoadPdfJs = async () => {
  const [pdfjs, worker] = await Promise.all([
    import('pdfjs-dist/legacy/build/pdf.mjs'),
    import('pdfjs-dist/legacy/build/pdf.worker.min.mjs?url'),
  ]);
  pdfjs.GlobalWorkerOptions.workerSrc = worker.default;
  return pdfjs as unknown as typeof PdfJs;
};

/**
 * A canvas with the first page, its short side "side" pixels and its long side no more than four times that. It fails
 * for a file that is damaged or needs a password.
 */
export async function drawFirstPage(
  file: Blob, side: number, load: LoadPdfJs, page: Document, timeout = TIMEOUT,
): Promise<HTMLCanvasElement> {
  const pdfjs = await load();
  // Reads only the parts of the file that PDF.js asks for, so that a large one is never all in memory.
  class FileRange extends pdfjs.PDFDataRangeTransport {
    override requestDataRange(begin: number, end: number): void {
      void file.slice(begin, end).arrayBuffer().then((part) => this.onDataRange(begin, new Uint8Array(part)));
    }
  }
  const task = pdfjs.getDocument({
    range: new FileRange(file.size, null),
    disableAutoFetch: true,
    disableStream: true,
    // The page's content policy allows no WebAssembly, so the decoders for scans run as plain script.
    useWasm: false,
    wasmUrl: `${VENDOR}/wasm/`,
    cMapUrl: `${VENDOR}/cmaps/`,
    standardFontDataUrl: `${VENDOR}/standard_fonts/`,
  });
  let timer: ReturnType<typeof setTimeout> | undefined;
  const draw = async () => {
    const first = await (await task.promise).getPage(1);
    const size = first.getViewport({ scale: 1 });
    const scale = Math.min(side / Math.min(size.width, size.height), (side * 4) / Math.max(size.width, size.height));
    const viewport = first.getViewport({ scale });
    const canvas = page.createElement('canvas');
    canvas.width = Math.max(1, Math.round(viewport.width));
    canvas.height = Math.max(1, Math.round(viewport.height));
    // "print" draws without waiting for screen frames, which a tab in the background does not get.
    await first.render({ canvas, viewport, intent: 'print' }).promise;
    return canvas;
  };
  try {
    return await Promise.race([
      draw(),
      new Promise<never>((_, reject) => {
        timer = setTimeout(() => reject(new Error('This PDF takes too long to draw.')), timeout);
      }),
    ]);
  } finally {
    clearTimeout(timer);
    await task.destroy();
  }
}
