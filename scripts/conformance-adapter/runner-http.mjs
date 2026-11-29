import http from 'node:http';
import https from 'node:https';
import { fail } from './policy.mjs';

export function createTargetHttpModule(boundary) {
  const target = boundary.target;
  function request(input, optionsOrCallback, callback) {
    let options;
    if (typeof input === 'string' || input instanceof URL) {
      const url = new URL(input);
      if (url.href !== target.href) throw boundary.deny('request-target-denied');
      options = {
        protocol: url.protocol, hostname: url.hostname, port: url.port,
        path: url.pathname + url.search,
        ...(typeof optionsOrCallback === 'object' ? optionsOrCallback : {})
      };
    } else {
      options = { ...input };
    }
    if (typeof optionsOrCallback === 'function') callback = optionsOrCallback;
    const allowed = ['protocol', 'hostname', 'host', 'port', 'path', 'method', 'headers', 'signal', 'timeout'];
    if (Object.keys(options).some(key => !allowed.includes(key))) throw boundary.deny('unsupported-runner-http-options');
    const protocol = options.protocol ?? target.protocol;
    const hostname = options.hostname ?? options.host;
    const port = Number(options.port || (protocol === 'https:' ? 443 : 80));
    if (protocol !== target.protocol || hostname !== target.hostname ||
        port !== Number(target.port || (target.protocol === 'https:' ? 443 : 80)) ||
        (options.path ?? '/') !== target.pathname) throw boundary.deny('request-target-denied');
    // The pinned helper loses URL.protocol before calling http.request. Restore
    // only the explicitly selected target scheme; never upgrade a different URL.
    const transport = protocol === 'https:' ? https : http;
    return transport.request({ ...options, protocol }, callback);
  }
  function get(...arguments_) {
    const result = request(...arguments_);
    result.end();
    return result;
  }
  return Object.assign(Object.create(http), { request, get });
}

let bound;
export function bindRunnerHttp(boundary) {
  if (bound) throw fail('runner-http-already-bound');
  bound = createTargetHttpModule(boundary);
}
export function request(...arguments_) {
  if (!bound) throw fail('runner-http-not-bound');
  return bound.request(...arguments_);
}
export function get(...arguments_) {
  if (!bound) throw fail('runner-http-not-bound');
  return bound.get(...arguments_);
}
export default Object.assign(Object.create(http), { request, get });
