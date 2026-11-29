import { X509Certificate } from 'node:crypto';
import { constants } from 'node:fs';
import { open } from 'node:fs/promises';
import manifest from './manifest.json' with { type: 'json' };
import { digest, fail, validateCaReference } from './policy.mjs';

export async function loadCaCertificate(config) {
  if (!config.caCertificate) return undefined;
  validateCaReference(config.caCertificate, config.target);
  if (typeof process.getuid !== 'function') throw fail('ca-certificate-owner-unavailable');
  let file;
  try {
    file = await open(config.caCertificate.filePath, constants.O_RDONLY | constants.O_NONBLOCK | constants.O_NOFOLLOW);
    const metadata = await file.stat();
    if (!metadata.isFile() || metadata.uid !== process.getuid() || (metadata.mode & 0o022) !== 0) {
      throw fail('ca-certificate-owner-denied');
    }
    const bytes = Buffer.alloc(manifest.tls.maxCaCertificateBytes + 1);
    let length = 0;
    while (length < bytes.length) {
      const { bytesRead } = await file.read(bytes, length, bytes.length - length);
      if (!bytesRead) break;
      length += bytesRead;
    }
    if (length > manifest.tls.maxCaCertificateBytes) throw fail('ca-certificate-size-limit');
    if (bytes.subarray(0, length).some(value => value > 127)) throw fail('invalid-ca-certificate');
    const pem = bytes.subarray(0, length).toString('ascii');
    const certificates = pem.match(/-----BEGIN CERTIFICATE-----[\s\S]*?-----END CERTIFICATE-----/g) ?? [];
    if (!certificates.length || certificates.length > manifest.tls.maxCaCertificates ||
        pem.replace(/-----BEGIN CERTIFICATE-----[\s\S]*?-----END CERTIFICATE-----/g, '').trim()) {
      throw fail('invalid-ca-certificate');
    }
    for (const certificate of certificates) {
      if (!new X509Certificate(certificate).ca) throw fail('invalid-ca-certificate');
    }
    return { pem, sha256: digest(bytes.subarray(0, length)) };
  } catch (error) {
    const known = new Set(['ca-certificate-owner-denied', 'ca-certificate-size-limit', 'invalid-ca-certificate']);
    throw fail(known.has(error.code) ? error.code : 'ca-certificate-unavailable');
  } finally { await file?.close(); }
}
