import { createHash } from 'node:crypto';
import { isAbsolute } from 'node:path';
import manifest from './manifest.json' with { type: 'json' };

export const DEFAULT_LIMITS = Object.freeze(manifest.limits);
export const RESPONSE_HEADER_BYTES = manifest.responseHeaderBytes;

export function requestPathDisposition(manifest, config, scenarioId, intention, hasCredential = false) {
  const condition = manifest.requestPathAudit.conditional.find(item => item.scenarioId === scenarioId);
  if (!condition) return {};
  const target = new URL(config.target);
  if (condition.kind === 'node-http') {
    if (!manifest.nodeHttpHooks.qualifiedRuntimeVersions.includes(process.versions.node)) {
      return { blocked: 'raw-http-runtime-unqualified' };
    }
    // HTTPS routing is an explicit bundle-scoped adaptation. Bracketed IPv6
    // hostname behavior remains unqualified rather than silently corrected.
    if (target.hostname.includes(':')) return { blocked: 'upstream-raw-ipv6-host' };
    return { nodeHttp: true };
  }
  if (intention !== condition.requiredIntention || hasCredential) return { blocked: condition.credentialBlockReason };
  if (!condition.allowedHostnames.includes(target.hostname)) {
    return { blocked: condition.targetBlockReason };
  }
  return { allowHostOverride: true };
}

export function digest(value) {
  return createHash('sha256').update(value).digest('hex');
}

export function fail(code) {
  const error = new Error(code);
  error.code = code;
  return error;
}

export function exactTarget(value, allowHttp = false) {
  let url;
  try { url = new URL(value); } catch { throw fail('invalid-target'); }
  if ((!allowHttp && url.protocol !== 'https:') ||
      !['http:', 'https:'].includes(url.protocol) || url.username || url.password ||
      url.search || url.hash || url.href !== value) throw fail('invalid-target');
  return url;
}

function keys(value, allowed) {
  if (!value || typeof value !== 'object' || Array.isArray(value) ||
      Object.keys(value).some(key => !allowed.includes(key))) throw fail('invalid-adapter-config');
}

export function validateCaReference(reference, target) {
  keys(reference, ['target', 'filePath']);
  if (!target.startsWith('https://') || reference.target !== target || typeof reference.filePath !== 'string' ||
      reference.filePath.length > 4096 || reference.filePath.includes('\0') || !isAbsolute(reference.filePath)) {
    throw fail('invalid-ca-certificate-reference');
  }
}

export function validateConfig(config, pin) {
  keys(config, ['target', 'credential', 'scenarioAuth', 'allowHttp', 'allowPrivateAddresses', 'limits', 'validationId', 'caCertificate']);
  if (config.validationId !== undefined && (typeof config.validationId !== 'string' ||
      !/^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$/.test(config.validationId))) throw fail('invalid-validation-id');
  for (const name of ['allowHttp', 'allowPrivateAddresses']) {
    if (config[name] !== undefined && typeof config[name] !== 'boolean') throw fail('invalid-adapter-config');
  }
  exactTarget(config.target, config.allowHttp);
  if (config.caCertificate !== undefined) validateCaReference(config.caCertificate, config.target);
  if (config.credential != null) {
    keys(config.credential, ['target', 'environmentVariable']);
    if (config.credential.target !== config.target ||
        !/^[A-Z][A-Z0-9_]{0,127}$/.test(config.credential.environmentVariable ?? '')) {
      throw fail('invalid-credential-reference');
    }
  }
  const expected = new Set([
    ...pin.requirementSet.requiredServerScenarios,
    ...pin.requirementSet.notScoredServerScenarios.map(item => item.scenarioId)
  ]);
  if (!Array.isArray(config.scenarioAuth) || config.scenarioAuth.length !== expected.size) {
    throw fail('incomplete-auth-intentions');
  }
  for (const item of config.scenarioAuth) {
    keys(item, ['scenarioId', 'intention']);
    if (!expected.delete(item.scenarioId) ||
        !['credential', 'omit', 'preserve'].includes(item.intention) ||
        (item.intention === 'credential' && !config.credential)) throw fail('invalid-auth-intention');
  }
  keys(config.limits ?? {}, Object.keys(DEFAULT_LIMITS));
  const limits = { ...DEFAULT_LIMITS, ...config.limits };
  for (const [name, limit] of Object.entries(limits)) {
    if (!Number.isSafeInteger(limit) || limit < 1 || limit > DEFAULT_LIMITS[name]) throw fail('invalid-adapter-limit');
  }
  return { ...config, limits };
}

export function resolveCredential(config, environment = process.env) {
  if (!config.credential) return undefined;
  const token = environment[config.credential.environmentVariable];
  // This adapter supports only static bearer tokens, not OAuth acquisition/refresh.
  if (typeof token !== 'string' || token.length < 8 || token.length > 4096 ||
      !/^[A-Za-z0-9._~+/-]+=*$/.test(token)) throw fail('credential-unavailable');
  return token;
}

export class CredentialGuard {
  constructor(values = []) {
    this.needles = [];
    for (const value of values) this.add(value);
  }
  add(value) {
    if (!value) return;
    for (const text of new Set([
      value, JSON.stringify(value).slice(1, -1), encodeURIComponent(value),
      Buffer.from(value).toString('base64'), Buffer.from(value).toString('base64url')
    ])) {
      if (!this.needles.some(needle => needle.equals(Buffer.from(text)))) this.needles.push(Buffer.from(text));
    }
  }
  check(value) {
    const bytes = Buffer.isBuffer(value) ? value : Buffer.from(value);
    if (this.needles.some(needle => bytes.includes(needle))) throw fail('credential-reflection');
  }
  stream() {
    let tail = Buffer.alloc(0);
    return chunk => {
      const bytes = Buffer.concat([tail, Buffer.from(chunk)]);
      this.check(bytes);
      const size = Math.max(0, ...this.needles.map(needle => needle.length - 1));
      tail = bytes.subarray(Math.max(0, bytes.length - size));
    };
  }
}
