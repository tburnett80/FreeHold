// Decodes a HEIC picture with libheif, off the page's own thread. The server sends this file its own content policy,
// which alone allows WebAssembly. libheif is LGPL and is loaded as it comes, from vendor/libheif.
let libheif;

self.onmessage = async ({ data }) => {
  try {
    libheif ??= (await import('./vendor/libheif/libheif-bundle.mjs')).default();
    const module = await libheif;
    await module.ready;
    const images = new module.HeifDecoder().decode(data);
    if (!images.length) throw new Error('No picture in the file.');
    const image = images[0];
    const width = image.get_width();
    const height = image.get_height();
    const pixels = new ImageData(width, height);
    await new Promise((resolve, reject) =>
      image.display(pixels, (shown) => (shown ? resolve() : reject(new Error('The picture could not be decoded.')))));
    for (const each of images) each.free();
    const canvas = new OffscreenCanvas(width, height);
    canvas.getContext('2d').putImageData(pixels, 0, 0);
    self.postMessage({ picture: await canvas.convertToBlob({ type: 'image/jpeg', quality: 0.92 }) });
  } catch (error) {
    self.postMessage({ error: String(error) });
  }
};
