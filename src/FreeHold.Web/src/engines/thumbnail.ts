// Saving a file's small picture, sealed in the browser for an encrypted account.
import { sha256 } from '@noble/hashes/sha2.js';
import type { ServerAccessor } from '../accessors/server.ts';
import { payloadOf } from './age.ts';
import { sealBytes } from './seal.ts';
import { thumbnailCode, type Vault } from './vault.ts';

export async function saveThumbnail(
  server: ServerAccessor, vault: Vault, fileId: string, picture: Uint8Array<ArrayBuffer>,
): Promise<void> {
  const identity = vault.identity;
  if (!identity) {
    await server.putThumbnail(fileId, picture, sha256(picture), null);
    return;
  }
  const content = await sealBytes(picture, identity.publicKey);
  await server.putThumbnail(fileId, content, sha256(content), {
    key: identity.publicKey, code: thumbnailCode(identity, fileId, sha256(payloadOf(content))),
  });
}
