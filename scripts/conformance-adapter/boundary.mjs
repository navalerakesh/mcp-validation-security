import { lookup } from 'node:dns/promises';
import { createRequire } from 'node:module';
import { join } from 'node:path';
import { isIP } from 'node:net';
import { checkServerIdentity, getCACertificates } from 'node:tls';
import { exactTarget, fail, RESPONSE_HEADER_BYTES } from './policy.mjs';
import { loadCaCertificate } from './ca-certificate.mjs';

export async function createRequestBoundary({ installationRoot, config, intention, token, guard, counters,
  allowHostOverride = false, caPem }) {
  const require = createRequire(join(installationRoot, 'package.json'));
  const ipaddr = require('ipaddr.js');
  const target = exactTarget(config.target, config.allowHttp);
  const hostname = target.hostname.replace(/^\[|\]$/g, '');
  caPem ??= (await loadCaCertificate(config))?.pem;
  const tlsOptions = target.protocol === 'https:' ? {
    rejectUnauthorized: true,
    servername: isIP(hostname) ? '' : hostname,
    checkServerIdentity: (_name, certificate) => checkServerIdentity(hostname, certificate),
    ...(caPem ? { ca: [...getCACertificates('default'), caPem] } : {})
  } : {};
  const addresses = await lookup(hostname, { all: true, verbatim: true });
  if (!addresses.length || addresses.some(({ address }) => {
    let parsed = ipaddr.parse(address);
    if (parsed.kind() === 'ipv6' && parsed.isIPv4MappedAddress()) parsed = parsed.toIPv4Address();
    return parsed.range() !== 'unicast' &&
      !(config.allowPrivateAddresses && ['private', 'loopback', 'uniqueLocal'].includes(parsed.range()));
  })) throw fail('address-denied');
  if (allowHostOverride && (intention !== 'omit' || token)) throw fail('host-header-denied');
  let active = 0;
  let violation;
  let positiveControlAccepted = false;
  let prerequisiteDebt;
  function deny(code) {
    violation ??= code;
    return fail(code);
  }
  function receive(bytes) {
    guard.check(bytes);
    if (Atomics.add(counters, 1, bytes.length) + bytes.length > config.limits.maxResponseBytes) {
      throw deny('response-limit');
    }
  }
  return {
    target, hostname, limits: config.limits, tlsOptions, deny,
    get violation() { return violation; },
    get positiveControlAccepted() { return positiveControlAccepted; },
    get prerequisiteDebt() { return prerequisiteDebt; },
    recordTransportError(error) {
      const code = error.code ?? error.cause?.code ?? '';
      if (typeof code !== 'string') return;
      if (code.startsWith('ERR_TLS_') || code.startsWith('ERR_SSL_') ||
          ['CERT_HAS_EXPIRED', 'DEPTH_ZERO_SELF_SIGNED_CERT', 'SELF_SIGNED_CERT_IN_CHAIN',
            'UNABLE_TO_VERIFY_LEAF_SIGNATURE', 'UNABLE_TO_GET_ISSUER_CERT_LOCALLY'].includes(code)) {
        deny('tls-validation-failed');
      }
    },
    lookup(_hostname, options, callback) {
      const selected = addresses.filter(item => !options.family || item.family === options.family);
      if (!selected.length) return callback(fail('address-denied'));
      if (options.all) callback(null, selected);
      else callback(null, selected[0].address, selected[0].family);
    },
    admit({ origin, path, method, headers }) {
      const requestUrl = new URL(path, origin);
      if (new URL(origin).origin !== target.origin || path !== target.pathname ||
          requestUrl.href !== target.href || requestUrl.username || requestUrl.password ||
          !['GET', 'POST', 'DELETE'].includes(method)) throw deny('request-target-denied');
      const authorizations = headers.filter(([name]) => name.toLowerCase() === 'authorization');
      if (authorizations.length > 1) throw deny('ambiguous-authorization');
      const host = headers.find(([name]) => name.toLowerCase() === 'host')?.[1] ?? target.host;
      if (host !== target.host && !allowHostOverride) throw deny('host-header-denied');
      if (headers.some(([name]) => ['proxy-authorization', 'cookie'].includes(name.toLowerCase()))) {
        throw deny('unsupported-credential-header');
      }
      if (intention === 'omit' && authorizations.length) throw deny('contradictory-auth-intention');
      for (const [, value] of authorizations) {
        guard.add(value);
        guard.add(value.replace(/^\S+\s+/, ''));
      }
      let authorization;
      if (intention === 'credential' && !authorizations.length) {
        if (!token) throw deny('credential-unavailable');
        authorization = `Bearer ${token}`;
      }
      if (active >= config.limits.maxConcurrency) throw deny('concurrency-limit');
      if (Atomics.load(counters, 0) >= config.limits.maxRequests) throw deny('request-limit');
      Atomics.add(counters, 0, 1);
      active += 1;
      let completed = false;
      const scan = guard.stream();
      return {
        authorization,
        complete() {
          if (!completed) { completed = true; active -= 1; }
        },
        headers(status, rawHeaders) {
          const pairs = [];
          for (let index = 0; index < rawHeaders.length; index += 2) {
            pairs.push([String(rawHeaders[index]).toLowerCase(), String(rawHeaders[index + 1])]);
          }
          const headerBytes = Buffer.concat(rawHeaders.map(value => Buffer.from(value)));
          if (headerBytes.length > RESPONSE_HEADER_BYTES) throw deny('response-limit');
          receive(headerBytes);
          if (authorization !== undefined && (status === 401 || status === 403)) {
            prerequisiteDebt = 'positive-credential-denied';
          }
          if (status >= 300 && status < 400 && pairs.some(([name]) => name === 'location')) throw deny('redirect-denied');
          if (pairs.some(([name, value]) => name === 'content-encoding' && value.toLowerCase() !== 'identity')) {
            throw deny('unsupported-content-encoding');
          }
          if (allowHostOverride && (status === 401 || pairs.some(([name]) => name === 'www-authenticate'))) {
            throw deny('dns-authentication-required');
          }
          if (allowHostOverride && host === target.host && status >= 200 && status < 300) positiveControlAccepted = true;
        },
        data(chunk) {
          const bytes = Buffer.from(chunk);
          scan(bytes);
          receive(bytes);
        },
        trailers(rawHeaders) { receive(Buffer.concat(rawHeaders.map(value => Buffer.from(value)))); }
      };
    }
  };
}
