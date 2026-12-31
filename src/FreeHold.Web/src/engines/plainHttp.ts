// Over plain HTTP from another computer, a browser offers no cryptography of its own. The age library then has to use
// its own code, which it only does when the browser says it does not support the call, not when the call is missing.
// Importing this file is what makes it say so.

export function sayUnsupported(crypto: Crypto): void {
  if (crypto.subtle) return;
  const refuse = () => Promise.reject(new DOMException('Not offered on this page.', 'NotSupportedError'));
  Object.defineProperty(crypto, 'subtle', { configurable: true, value: { importKey: refuse } });
}

sayUnsupported(globalThis.crypto);
