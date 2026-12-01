// Zero-dependency Minisign release signer & verifier (Node 24 built-in node:crypto).
// Produces the exact base64-wrapped 4-line Minisign BLAKE2b signature format verified by
// dotnet/Assembly.Infrastructure/Remote/Install/RemoteReleaseTrust.cs and latest.json.
//
// Usage:
//   node scripts/sign-release.ts sign <file> [<file2> ...]
//   node scripts/sign-release.ts keygen [--out-secret <path>] [--out-public <path>]
//   node scripts/sign-release.ts verify <file> <sig-file> <public-key>
import {
  createHash,
  createPrivateKey,
  createPublicKey,
  randomBytes,
  scryptSync,
  sign,
  timingSafeEqual,
  verify,
  type KeyObject,
} from 'node:crypto';
import { createReadStream, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { basename, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

const SIG_ALG = Buffer.from('Ed', 'ascii');
const PREHASH_SIG_ALG = Buffer.from('ED', 'ascii');
const KDF_SCRYPT = Buffer.from('Sc', 'ascii');
const KDF_NONE = Buffer.from([0, 0]);
const CKSUM_BLAKE2B = Buffer.from('B2', 'ascii');

const KEY_ID_LEN = 8;
const SEED_LEN = 32;
const PUB_LEN = 32;
const SK_LEN = SEED_LEN + PUB_LEN;
const CHK_LEN = 32;
const SIG_LEN = 64;
const PAYLOAD_LEN = KEY_ID_LEN + SK_LEN + CHK_LEN; // 104
const SALT_LEN = 32;
const KDF_HEADER_LEN = SALT_LEN + 8 + 8; // 48
const SECKEY_LEN = 2 + 2 + 2 + KDF_HEADER_LEN + PAYLOAD_LEN; // 158
const COMPACT_UNENCRYPTED_SECKEY_LEN = 2 + 2 + 2 + PAYLOAD_LEN; // 110
const PUBKEY_LEN = 2 + KEY_ID_LEN + PUB_LEN; // 42
const SIG_RECORD_LEN = 2 + KEY_ID_LEN + SIG_LEN; // 74

// Matches rust-minisign / tauri signer interactive scrypt defaults (N=32768, r=8, p=1 -> 32 MiB).
const DEFAULT_OPSLIMIT = 1_048_576n;
const DEFAULT_MEMLIMIT = 33_554_432n;
// Standard C minisign SENSITIVE uses 1 GiB; cap at 4 GiB to reject corrupted headers safely.
const MAX_SCRYPT_MEMLIMIT = 4n * 1024n * 1024n * 1024n;

const ED25519_PKCS8_PREFIX = Buffer.from('302e020100300506032b657004220420', 'hex');
const ED25519_SPKI_PREFIX = Buffer.from('302a300506032b6570032100', 'hex');

// RFC 7693 BLAKE2b constants. Node's OpenSSL binding only exposes blake2b512 (64-byte) and rejects
// outputLength=32, while Minisign key checksums require BLAKE2b-256 (32-byte digest parameter).
const BLAKE2B_IV = [
  0x6a09e667f3bcc908n, 0xbb67ae8584caa73bn, 0x3c6ef372fe94f82bn, 0xa54ff53a5f1d36f1n,
  0x510e527fade682d1n, 0x9b05688c2b3e6c1fn, 0x1f83d9abfb41bd6bn, 0x5be0cd19137e2179n,
] as const;

const BLAKE2B_SIGMA: readonly (readonly number[])[] = [
  [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
  [14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3],
  [11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4],
  [7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8],
  [9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13],
  [2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9],
  [12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11],
  [13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10],
  [6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5],
  [10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0],
];

const MASK64 = 0xffffffffffffffffn;
const rotr64 = (value: bigint, bits: bigint): bigint => ((value >> bits) | (value << (64n - bits))) & MASK64;

export function blake2b256(input: Uint8Array): Buffer {
  const bytes = Buffer.from(input.buffer, input.byteOffset, input.byteLength);
  const h = [...BLAKE2B_IV];
  h[0] ^= 0x01010000n ^ 32n;
  const v = new Array<bigint>(16);
  const m = new Array<bigint>(16);

  const compress = (block: Buffer, counter: bigint, isLast: boolean) => {
    for (let i = 0; i < 8; i += 1) {
      v[i] = h[i];
      v[i + 8] = BLAKE2B_IV[i];
    }
    v[12] ^= counter & MASK64;
    v[13] ^= (counter >> 64n) & MASK64;
    if (isLast) v[14] ^= MASK64;
    for (let i = 0; i < 16; i += 1) m[i] = block.readBigUInt64LE(i * 8);
    const mix = (a: number, b: number, c: number, d: number, x: bigint, y: bigint) => {
      v[a] = (v[a] + v[b] + x) & MASK64;
      v[d] = rotr64(v[d] ^ v[a], 32n);
      v[c] = (v[c] + v[d]) & MASK64;
      v[b] = rotr64(v[b] ^ v[c], 24n);
      v[a] = (v[a] + v[b] + y) & MASK64;
      v[d] = rotr64(v[d] ^ v[a], 16n);
      v[c] = (v[c] + v[d]) & MASK64;
      v[b] = rotr64(v[b] ^ v[c], 63n);
    };
    for (let round = 0; round < 12; round += 1) {
      const s = BLAKE2B_SIGMA[round % 10];
      mix(0, 4, 8, 12, m[s[0]], m[s[1]]);
      mix(1, 5, 9, 13, m[s[2]], m[s[3]]);
      mix(2, 6, 10, 14, m[s[4]], m[s[5]]);
      mix(3, 7, 11, 15, m[s[6]], m[s[7]]);
      mix(0, 5, 10, 15, m[s[8]], m[s[9]]);
      mix(1, 6, 11, 12, m[s[10]], m[s[11]]);
      mix(2, 7, 8, 13, m[s[12]], m[s[13]]);
      mix(3, 4, 9, 14, m[s[14]], m[s[15]]);
    }
    for (let i = 0; i < 8; i += 1) h[i] ^= v[i] ^ v[i + 8];
  };

  let offset = 0;
  while (bytes.length - offset > 128) {
    compress(bytes.subarray(offset, offset + 128), BigInt(offset + 128), false);
    offset += 128;
  }
  const lastBlock = Buffer.alloc(128);
  bytes.copy(lastBlock, 0, offset, bytes.length);
  compress(lastBlock, BigInt(bytes.length), true);

  const out = Buffer.alloc(32);
  for (let i = 0; i < 4; i += 1) out.writeBigUInt64LE(h[i], i * 8);
  return out;
}

export interface ScryptParams {
  N: number;
  r: number;
  p: number;
  maxmem: number;
}

// Exact port of libsodium's crypto_pwhash_scryptsalsa208sha256_pickparams used by minisign & tauri signer.
export function pickScryptParams(opslimit: bigint, memlimit: bigint): ScryptParams {
  if (memlimit <= 0n) throw new Error('Invalid scrypt memlimit in Minisign secret key');
  if (memlimit > MAX_SCRYPT_MEMLIMIT) {
    throw new Error(`Minisign scrypt memlimit (${memlimit} bytes) exceeds supported maximum (${MAX_SCRYPT_MEMLIMIT} bytes)`);
  }
  const ops = opslimit < 32768n ? 32768n : opslimit;
  const r = 8;
  let nLog2 = 1;
  let p: number;
  if (ops < memlimit / 32n) {
    p = 1;
    const maxN = ops / BigInt(r * 4);
    for (nLog2 = 1; nLog2 < 63; nLog2 += 1) {
      if ((1n << BigInt(nLog2)) > maxN / 2n) break;
    }
  } else {
    const maxN = memlimit / BigInt(r * 128);
    for (nLog2 = 1; nLog2 < 63; nLog2 += 1) {
      if ((1n << BigInt(nLog2)) > maxN / 2n) break;
    }
    let maxrp = (ops / 4n) / (1n << BigInt(nLog2));
    if (maxrp > 0x3fffffffn) maxrp = 0x3fffffffn;
    p = Number(maxrp / BigInt(r));
  }
  if (nLog2 > 24 || p < 1) throw new Error('Unsupported scrypt parameters in Minisign secret key');
  const N = 2 ** nLog2;
  const requiredMem = 128 * r * (N + p + 2);
  const maxmem = Math.max(256 * 1024 * 1024, Number(memlimit) + 64 * 1024 * 1024, requiredMem + 64 * 1024 * 1024);
  return { N, r, p, maxmem };
}

function decodeBase64Strict(input: string, label: string, allowWhitespace = false): Buffer {
  const compact = allowWhitespace ? input.replace(/\s+/g, '') : input.trim();
  if (!compact || compact.length % 4 !== 0 || !/^[A-Za-z0-9+/]*={0,2}$/.test(compact)) {
    throw new Error(`Invalid base64 in ${label}`);
  }
  const bytes = Buffer.from(compact, 'base64');
  if (bytes.toString('base64') !== compact) {
    throw new Error(`Non-canonical base64 in ${label}`);
  }
  return bytes;
}

function splitBoxLines(text: string): string[] {
  const lines = text.replace(/\r\n?/g, '\n').split('\n');
  while (lines.length > 0 && lines[lines.length - 1] === '') lines.pop();
  return lines;
}

function encodePublicKey(keyId: Buffer, publicKeyBytes: Buffer): string {
  return Buffer.concat([SIG_ALG, keyId, publicKeyBytes]).toString('base64');
}

function formatKeyIdHex(keyId: Buffer): string {
  return Buffer.from(keyId).reverse().toString('hex').toUpperCase();
}

export interface ParsedSecretKey {
  keyId: Buffer;
  privateKey: KeyObject;
  publicKeyBytes: Buffer;
  publicKey: string;
}

export function parseSecretKey(rawKey: string, password = ''): ParsedSecretKey {
  const trimmed = rawKey.trim();
  if (!trimmed) throw new Error('Signing private key is empty');

  let boxText = trimmed;
  if (!boxText.startsWith('untrusted comment:')) {
    const unwrapped = decodeBase64Strict(trimmed, 'secret key envelope', true).toString('utf8').trim();
    if (!unwrapped.startsWith('untrusted comment:')) {
      throw new Error('Invalid Minisign secret key: expected "untrusted comment:" header');
    }
    boxText = unwrapped;
  }

  const lines = splitBoxLines(boxText);
  if (lines.length !== 2 || !lines[0].startsWith('untrusted comment:')) {
    throw new Error('Invalid Minisign secret key: expected a 2-line key box');
  }
  const bin = decodeBase64Strict(lines[1], 'secret key payload');
  if (bin.length < 6) throw new Error('Invalid Minisign secret key: payload too short');

  const sigAlg = bin.subarray(0, 2);
  const kdfAlg = bin.subarray(2, 4);
  const cksumAlg = bin.subarray(4, 6);
  if (!sigAlg.equals(SIG_ALG)) throw new Error('Unsupported Minisign signature algorithm (expected "Ed")');
  if (!cksumAlg.equals(CKSUM_BLAKE2B)) throw new Error('Unsupported Minisign checksum algorithm (expected "B2")');

  const plain = Buffer.alloc(PAYLOAD_LEN);
  let keystream: Buffer | undefined;
  let cksumInput: Buffer | undefined;
  let pkcs8Der: Buffer | undefined;
  try {
    if (kdfAlg.equals(KDF_SCRYPT)) {
      if (bin.length !== SECKEY_LEN) {
        throw new Error(`Invalid encrypted Minisign secret key length: ${bin.length} (expected ${SECKEY_LEN})`);
      }
      const salt = bin.subarray(6, 6 + SALT_LEN);
      const opslimit = bin.readBigUInt64LE(6 + SALT_LEN);
      const memlimit = bin.readBigUInt64LE(6 + SALT_LEN + 8);
      const encrypted = bin.subarray(6 + KDF_HEADER_LEN, SECKEY_LEN);
      const { N, r, p, maxmem } = pickScryptParams(opslimit, memlimit);
      keystream = scryptSync(Buffer.from(password, 'utf8'), salt, PAYLOAD_LEN, { N, r, p, maxmem });
      for (let i = 0; i < PAYLOAD_LEN; i += 1) plain[i] = encrypted[i] ^ keystream[i];
    } else if (kdfAlg.equals(KDF_NONE)) {
      if (bin.length === SECKEY_LEN) {
        bin.copy(plain, 0, 6 + KDF_HEADER_LEN, SECKEY_LEN);
      } else if (bin.length === COMPACT_UNENCRYPTED_SECKEY_LEN) {
        bin.copy(plain, 0, 6, COMPACT_UNENCRYPTED_SECKEY_LEN);
      } else {
        throw new Error(`Invalid unencrypted Minisign secret key length: ${bin.length}`);
      }
    } else {
      throw new Error(`Unsupported Minisign KDF algorithm: 0x${kdfAlg.toString('hex')}`);
    }

    const keyId = Buffer.from(plain.subarray(0, KEY_ID_LEN));
    const sk = plain.subarray(KEY_ID_LEN, KEY_ID_LEN + SK_LEN);
    const seed = sk.subarray(0, SEED_LEN);
    const embeddedPub = sk.subarray(SEED_LEN, SK_LEN);
    const checksum = plain.subarray(KEY_ID_LEN + SK_LEN, PAYLOAD_LEN);

    cksumInput = Buffer.concat([sigAlg, keyId, sk]);
    const expectedChecksum = blake2b256(cksumInput);
    if (!timingSafeEqual(checksum, expectedChecksum)) {
      throw new Error('Minisign secret key checksum mismatch (wrong password or corrupted key)');
    }

    pkcs8Der = Buffer.concat([ED25519_PKCS8_PREFIX, seed]);
    const privateKey = createPrivateKey({ key: pkcs8Der, format: 'der', type: 'pkcs8' });
    const derivedPub = Buffer.from(createPublicKey(privateKey).export({ format: 'der', type: 'spki' }).subarray(-PUB_LEN));
    if (!timingSafeEqual(derivedPub, embeddedPub)) {
      throw new Error('Minisign secret key embedded public key does not match private seed');
    }

    return {
      keyId,
      privateKey,
      publicKeyBytes: derivedPub,
      publicKey: encodePublicKey(keyId, derivedPub),
    };
  } finally {
    plain.fill(0);
    keystream?.fill(0);
    cksumInput?.fill(0);
    pkcs8Der?.fill(0);
  }
}

export interface ParsedPublicKey {
  keyId: Buffer;
  publicKeyBytes: Buffer;
  publicKeyObject: KeyObject;
}

export function parsePublicKey(publicKeyInput: string): ParsedPublicKey {
  const trimmed = publicKeyInput.trim();
  if (!trimmed) throw new Error('Minisign public key is empty');

  let rawBytes: Buffer;
  if (trimmed.startsWith('untrusted comment:')) {
    const lines = splitBoxLines(trimmed);
    if (lines.length !== 2) throw new Error('Invalid Minisign public key box');
    rawBytes = decodeBase64Strict(lines[1], 'public key');
  } else {
    const decoded = decodeBase64Strict(trimmed, 'public key', true);
    if (decoded.length === PUBKEY_LEN && decoded.subarray(0, 2).equals(SIG_ALG)) {
      rawBytes = decoded;
    } else {
      const unwrapped = decoded.toString('utf8').trim();
      if (!unwrapped.startsWith('untrusted comment:')) {
        throw new Error('Invalid Minisign public key format');
      }
      const lines = splitBoxLines(unwrapped);
      if (lines.length !== 2) throw new Error('Invalid base64-wrapped Minisign public key box');
      rawBytes = decodeBase64Strict(lines[1], 'wrapped public key');
    }
  }

  if (rawBytes.length !== PUBKEY_LEN || !rawBytes.subarray(0, 2).equals(SIG_ALG)) {
    throw new Error('Invalid Minisign public key header or length');
  }
  const keyId = Buffer.from(rawBytes.subarray(2, 2 + KEY_ID_LEN));
  const publicKeyBytes = Buffer.from(rawBytes.subarray(2 + KEY_ID_LEN, PUBKEY_LEN));
  const publicKeyObject = createPublicKey({
    key: Buffer.concat([ED25519_SPKI_PREFIX, publicKeyBytes]),
    format: 'der',
    type: 'spki',
  });
  return { keyId, publicKeyBytes, publicKeyObject };
}

export function signDigest(digest64: Buffer, secretKey: ParsedSecretKey, fileName: string, timestamp?: number): string {
  if (digest64.length !== 64) throw new Error(`Expected 64-byte BLAKE2b-512 digest, got ${digest64.length}`);
  if (!fileName || /[\r\n]/.test(fileName)) throw new Error('Signed file name must be non-empty and single-line');

  const rawSig = sign(null, digest64, secretKey.privateKey);
  const unix = timestamp ?? Math.floor(Date.now() / 1000);
  const trustedComment = `timestamp:${unix}\tfile:${fileName}`;
  const globalSig = sign(null, Buffer.concat([rawSig, Buffer.from(trustedComment, 'utf8')]), secretKey.privateKey);
  const sigLine = Buffer.concat([PREHASH_SIG_ALG, secretKey.keyId, rawSig]).toString('base64');
  const minisignText = [
    'untrusted comment: signature from assembly secret key',
    sigLine,
    `trusted comment: ${trustedComment}`,
    globalSig.toString('base64'),
  ].join('\n') + '\n';
  return Buffer.from(minisignText, 'utf8').toString('base64');
}

export function signBuffer(data: Uint8Array, secretKey: ParsedSecretKey, fileName: string, timestamp?: number): string {
  const digest = createHash('blake2b512').update(data).digest();
  return signDigest(digest, secretKey, fileName, timestamp);
}

export async function hashFileBlake2b512(filePath: string): Promise<Buffer> {
  const hash = createHash('blake2b512');
  for await (const chunk of createReadStream(filePath)) {
    hash.update(chunk);
  }
  return hash.digest();
}

function writeFileAtomic(targetPath: string, content: string, mode?: number): void {
  const tempPath = `${targetPath}.${process.pid}.${randomBytes(6).toString('hex')}.tmp`;
  try {
    writeFileSync(tempPath, content, mode !== undefined ? { encoding: 'utf8', mode } : 'utf8');
    renameSync(tempPath, targetPath);
  } catch (error) {
    rmSync(tempPath, { force: true });
    throw error;
  }
}

export async function signFile(filePath: string, secretKey: ParsedSecretKey, timestamp?: number): Promise<string> {
  const digest = await hashFileBlake2b512(filePath);
  const signatureBase64 = signDigest(digest, secretKey, basename(filePath), timestamp);
  const sigPath = `${filePath}.sig`;
  writeFileAtomic(sigPath, signatureBase64);
  return sigPath;
}

export interface VerifiedSignature {
  untrustedComment: string;
  trustedComment: string;
}

export function verifyDigest(
  digest64: Buffer,
  sigBytes: Uint8Array | string,
  publicKeyBase64: string,
): VerifiedSignature {
  if (digest64.length !== 64) throw new Error(`Expected 64-byte BLAKE2b-512 digest, got ${digest64.length}`);
  const key = parsePublicKey(publicKeyBase64);
  const sigTextInput = typeof sigBytes === 'string' ? sigBytes : Buffer.from(sigBytes).toString('utf8');
  const minisignText = decodeBase64Strict(sigTextInput, 'signature envelope', true).toString('utf8');
  const lines = splitBoxLines(minisignText);
  if (lines.length !== 4 || !lines[0].startsWith('untrusted comment: ') || !lines[2].startsWith('trusted comment: ')) {
    throw new Error('Malformed Minisign signature structure');
  }

  const sigRecord = decodeBase64Strict(lines[1], 'signature line');
  if (sigRecord.length !== SIG_RECORD_LEN || !sigRecord.subarray(0, 2).equals(PREHASH_SIG_ALG)) {
    throw new Error('Invalid Minisign signature algorithm or length (expected BLAKE2b prehashed "ED")');
  }
  const sigKeyId = sigRecord.subarray(2, 2 + KEY_ID_LEN);
  if (!timingSafeEqual(sigKeyId, key.keyId)) {
    throw new Error('Minisign signature key ID does not match public key');
  }

  const rawSig = sigRecord.subarray(2 + KEY_ID_LEN, SIG_RECORD_LEN);
  if (!verify(null, digest64, key.publicKeyObject, rawSig)) {
    throw new Error('Minisign payload signature verification failed');
  }

  const trustedComment = lines[2].slice('trusted comment: '.length);
  const globalSig = decodeBase64Strict(lines[3], 'global signature line');
  if (globalSig.length !== SIG_LEN) {
    throw new Error('Invalid Minisign global signature length');
  }
  const globalMessage = Buffer.concat([rawSig, Buffer.from(trustedComment, 'utf8')]);
  if (!verify(null, globalMessage, key.publicKeyObject, globalSig)) {
    throw new Error('Minisign trusted comment signature verification failed');
  }

  return {
    untrustedComment: lines[0].slice('untrusted comment: '.length),
    trustedComment,
  };
}

export function verifySignature(
  data: Uint8Array,
  sigBytes: Uint8Array | string,
  publicKeyBase64: string,
): VerifiedSignature {
  const digest = createHash('blake2b512').update(data).digest();
  return verifyDigest(digest, sigBytes, publicKeyBase64);
}

export async function verifyFile(
  filePath: string,
  sigFilePath: string,
  publicKeyBase64: string,
): Promise<VerifiedSignature> {
  const digest = await hashFileBlake2b512(filePath);
  const sigBytes = readFileSync(sigFilePath);
  return verifyDigest(digest, sigBytes, publicKeyBase64);
}

export interface GeneratedKeyPair {
  secretKeyBase64: string;
  secretKeyText: string;
  publicKey: string;
  publicKeyText: string;
  keyIdHex: string;
}

export function generateKeyPair(password?: string): GeneratedKeyPair {
  const seed = randomBytes(SEED_LEN);
  const keyId = randomBytes(KEY_ID_LEN);
  const pkcs8Der = Buffer.concat([ED25519_PKCS8_PREFIX, seed]);
  let keystream: Buffer | undefined;
  let sk: Buffer | undefined;
  let cksumInput: Buffer | undefined;
  const payload = Buffer.alloc(PAYLOAD_LEN);
  try {
    const privateKey = createPrivateKey({ key: pkcs8Der, format: 'der', type: 'pkcs8' });
    const publicKeyBytes = Buffer.from(createPublicKey(privateKey).export({ format: 'der', type: 'spki' }).subarray(-PUB_LEN));
    sk = Buffer.concat([seed, publicKeyBytes]);
    cksumInput = Buffer.concat([SIG_ALG, keyId, sk]);
    const checksum = blake2b256(cksumInput);

    keyId.copy(payload, 0);
    sk.copy(payload, KEY_ID_LEN);
    checksum.copy(payload, KEY_ID_LEN + SK_LEN);

    let bin: Buffer;
    let untrustedComment: string;
    if (password !== undefined && password.length > 0) {
      const salt = randomBytes(SALT_LEN);
      const opsBuf = Buffer.alloc(8);
      const memBuf = Buffer.alloc(8);
      opsBuf.writeBigUInt64LE(DEFAULT_OPSLIMIT);
      memBuf.writeBigUInt64LE(DEFAULT_MEMLIMIT);
      const { N, r, p, maxmem } = pickScryptParams(DEFAULT_OPSLIMIT, DEFAULT_MEMLIMIT);
      keystream = scryptSync(Buffer.from(password, 'utf8'), salt, PAYLOAD_LEN, { N, r, p, maxmem });
      const encrypted = Buffer.alloc(PAYLOAD_LEN);
      for (let i = 0; i < PAYLOAD_LEN; i += 1) encrypted[i] = payload[i] ^ keystream[i];
      bin = Buffer.concat([SIG_ALG, KDF_SCRYPT, CKSUM_BLAKE2B, salt, opsBuf, memBuf, encrypted]);
      untrustedComment = 'untrusted comment: assembly encrypted secret key';
    } else {
      bin = Buffer.concat([SIG_ALG, KDF_NONE, CKSUM_BLAKE2B, Buffer.alloc(KDF_HEADER_LEN), payload]);
      untrustedComment = 'untrusted comment: assembly unencrypted secret key';
    }

    const secretKeyText = `${untrustedComment}\n${bin.toString('base64')}\n`;
    const secretKeyBase64 = Buffer.from(secretKeyText, 'utf8').toString('base64');
    const publicKey = encodePublicKey(keyId, publicKeyBytes);
    const keyIdHex = formatKeyIdHex(keyId);
    const publicKeyText = `untrusted comment: minisign public key: ${keyIdHex}\n${publicKey}\n`;
    return { secretKeyBase64, secretKeyText, publicKey, publicKeyText, keyIdHex };
  } finally {
    seed.fill(0);
    pkcs8Der.fill(0);
    sk?.fill(0);
    cksumInput?.fill(0);
    payload.fill(0);
    keystream?.fill(0);
  }
}

function parseKeygenOptions(args: string[]): { outSecret?: string; outPublic?: string } {
  let outSecret: string | undefined;
  let outPublic: string | undefined;
  for (let i = 0; i < args.length; i += 1) {
    const arg = args[i];
    if (arg === '--out-secret') {
      outSecret = args[++i];
      if (!outSecret) throw new Error('Missing value for --out-secret');
    } else if (arg === '--out-public') {
      outPublic = args[++i];
      if (!outPublic) throw new Error('Missing value for --out-public');
    } else {
      throw new Error(`Unknown keygen option: ${arg}`);
    }
  }
  return { outSecret, outPublic };
}

async function main(args: string[]): Promise<void> {
  const [command, ...rest] = args;
  if (command === 'sign') {
    if (rest.length === 0) throw new Error('Usage: node scripts/sign-release.ts sign <file> [<file2> ...]');
    const rawKey = process.env.ASSEMBLY_SIGNING_PRIVATE_KEY ?? '';
    if (!rawKey.trim()) {
      throw new Error('ASSEMBLY_SIGNING_PRIVATE_KEY environment variable is required and must not be empty');
    }
    const password = process.env.ASSEMBLY_SIGNING_PRIVATE_KEY_PASSWORD ?? '';
    const secretKey = parseSecretKey(rawKey, password);
    for (const file of rest) {
      const sigPath = await signFile(file, secretKey);
      console.log(`Signed ${file} -> ${sigPath}`);
    }
    return;
  }

  if (command === 'keygen') {
    const { outSecret, outPublic } = parseKeygenOptions(rest);
    const password = process.env.ASSEMBLY_SIGNING_PRIVATE_KEY_PASSWORD;
    const pair = generateKeyPair(password);
    if (outSecret) writeFileAtomic(outSecret, pair.secretKeyBase64, 0o600);
    if (outPublic) writeFileAtomic(outPublic, `${pair.publicKey}\n`, 0o644);
    if (!outSecret) console.log(`ASSEMBLY_SIGNING_PRIVATE_KEY=${pair.secretKeyBase64}`);
    if (!outPublic) console.log(`ASSEMBLY_SIGNING_PUBLIC_KEY=${pair.publicKey}`);
    return;
  }

  if (command === 'verify') {
    if (rest.length !== 3) throw new Error('Usage: node scripts/sign-release.ts verify <file> <sig-file> <public-key>');
    const [filePath, sigPath, publicKey] = rest;
    const verified = await verifyFile(filePath, sigPath, publicKey);
    console.log(`Verified ${filePath} (${verified.trustedComment})`);
    return;
  }

  throw new Error(
    'Usage: node scripts/sign-release.ts sign <file> [<file2> ...] | keygen [--out-secret <path>] [--out-public <path>] | verify <file> <sig-file> <public-key>',
  );
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  main(process.argv.slice(2)).catch((error) => {
    console.error(error instanceof Error ? error.message : String(error));
    process.exitCode = 1;
  });
}
