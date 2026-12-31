import { describe, expect, it, vi } from 'vitest';
import { drawFirstPage, type LoadPdfJs } from '../src/accessors/pdfPage.ts';

interface Made {
  range: { requestDataRange(begin: number, end: number): void };
  useWasm: boolean;
}

function setup({ width = 612, height = 792, fail = false, hang = false } = {}) {
  const destroy = vi.fn(async () => {});
  const render = vi.fn(() => ({ promise: Promise.resolve() }));
  const got: { begin: number; data: Uint8Array }[] = [];
  let options!: Made;
  class Transport {
    onDataRange(begin: number, data: Uint8Array) {
      got.push({ begin, data });
    }
  }
  const load = (async () => ({
    PDFDataRangeTransport: Transport,
    getDocument: (given: Made) => {
      options = given;
      const promise = hang ? new Promise(() => {}) : fail ? Promise.reject(new Error('needs a password'))
        : Promise.resolve({
          getPage: async () => ({
            getViewport: ({ scale }: { scale: number }) => ({ width: width * scale, height: height * scale }),
            render,
          }),
        });
      return { promise, destroy };
    },
  })) as unknown as LoadPdfJs;
  const page = { createElement: () => ({ width: 0, height: 0 }) } as unknown as Document;
  return { load, page, destroy, render, got, options: () => options };
}

describe('drawFirstPage', () => {
  const file = new Blob(['0123456789']);

  it.each([
    [612, 792, 320, 414],
    [792, 612, 414, 320],
    [100, 100, 320, 320],
    [100, 1000, 128, 1280],
  ])('drawFirstPage_%sBy%s_Is%sBy%s', async (width, height, wide, high) => {
    const { load, page, destroy, render } = setup({ width, height });

    const canvas = await drawFirstPage(file, 320, load, page);

    expect([canvas.width, canvas.height]).toEqual([wide, high]);
    expect(render).toHaveBeenCalledWith(expect.objectContaining({ intent: 'print' }));
    expect(destroy).toHaveBeenCalled();
  });

  it('drawFirstPage_ReadsThePartsAskedFor_WithoutWebAssembly', async () => {
    const { load, page, got, options } = setup();
    await drawFirstPage(file, 320, load, page);

    options().range.requestDataRange(2, 5);

    await vi.waitFor(() => expect(got).toHaveLength(1));
    expect(got[0].begin).toBe(2);
    expect(new TextDecoder().decode(got[0].data)).toBe('234');
    expect(options().useWasm).toBe(false);
  });

  it.each([[{ fail: true }, 'password'], [{ hang: true }, 'too long']])(
    'drawFirstPage_%o_Fails', async (how, message) => {
      const { load, page, destroy } = setup(how);

      await expect(drawFirstPage(file, 320, load, page, 10)).rejects.toThrow(message);
      expect(destroy).toHaveBeenCalled();
    });
});
