// Reads the backup of a private key, as the iPhone app or age-keygen writes it, with or without a password.
import { armor, Decrypter, identityToRecipient } from 'age-encryption';
import { text } from './bytes.ts';
import './plainHttp.ts';

export interface Identity {
  /** "AGE-SECRET-KEY-1..." */
  secret: string;
  /** "age1..." */
  publicKey: string;
}

const BEGIN = '-----BEGIN AGE ENCRYPTED FILE-----';

export class KeyError extends Error {}

export function isLocked(backup: Uint8Array): boolean {
  const start = text(backup.subarray(0, 4096));
  return start.startsWith('age-encryption.org/v1') || start.includes(BEGIN);
}

/** The key in a backup that was pasted or opened. It may have lost its line breaks. */
export async function readIdentity(backup: Uint8Array, password: string): Promise<Identity> {
  let content = text(backup);
  if (isLocked(backup)) {
    if (!password) throw new KeyError('This key file is locked. Enter its password.');
    let file = backup;
    const begin = content.indexOf(BEGIN);
    if (begin >= 0) {
      const lines = content.slice(begin + BEGIN.length).split('-----END')[0].replace(/\s+/g, '');
      file = armor.decode(`${BEGIN}\n${lines.replace(/.{64}(?=.)/g, '$&\n')}\n-----END AGE ENCRYPTED FILE-----\n`);
    }
    const decrypter = new Decrypter();
    decrypter.addPassphrase(password);
    try {
      content = text(await decrypter.decrypt(file));
    } catch {
      throw new KeyError('That password does not open this key file.');
    }
  }
  const found = /AGE-SECRET-KEY-1[0-9A-Z]{58}/i.exec(content);
  if (!found) throw new KeyError('There is no FreeHold key in that file.');
  const secret = found[0].toUpperCase();
  try {
    return { secret, publicKey: await identityToRecipient(secret) };
  } catch {
    throw new KeyError('That key is damaged.');
  }
}
