import http from 'node:http';
import https from 'node:https';
import { channel } from 'node:diagnostics_channel';
import { RESPONSE_HEADER_BYTES } from './policy.mjs';

export function installNodeHttpHooks(boundary, manifest) {
  if (!manifest.nodeHttpHooks.qualifiedRuntimeVersions.includes(process.versions.node)) {
    throw boundary.deny('raw-http-runtime-unqualified');
  }
  let closed = false;
  const originalHttp = http.globalAgent;
  const originalHttps = https.globalAgent;
  function agent(Base) {
    return new class extends Base {
      constructor() {
        super({
          keepAlive: true, maxSockets: boundary.limits.maxConcurrency,
          maxTotalSockets: boundary.limits.maxConcurrency,
          timeout: boundary.limits.scenarioTimeoutMs,
          maxHeaderSize: RESPONSE_HEADER_BYTES
        });
      }
      createConnection(options, callback) {
        // Delay dialing until the documented pre-send channel has admitted the
        // request. No private Agent.addRequest override or socket-byte rewriting.
        queueMicrotask(() => {
          try {
            const hostname = String(options.host).replace(/^\[|\]$/g, '');
            if (closed || boundary.violation) throw boundary.deny(boundary.violation ?? 'raw-http-closed');
            if (this.protocol !== boundary.target.protocol || hostname !== boundary.hostname ||
                Number(options.port) !== Number(boundary.target.port || (this.protocol === 'https:' ? 443 : 80)) ||
                options.socketPath || options.path) throw boundary.deny('request-target-denied');
            const socket = super.createConnection({
              ...options, lookup: boundary.lookup, ...boundary.tlsOptions
            });
            callback(null, socket);
          } catch (error) { callback(boundary.deny(error.code ?? 'transport-failed')); }
        });
      }
    }();
  }
  const httpAgent = agent(http.Agent);
  const httpsAgent = agent(https.Agent);
  const created = channel(manifest.nodeHttpHooks.channel);
  const onCreated = ({ request }) => {
    let admission;
    try {
      if (request.agent !== httpAgent && request.agent !== httpsAgent) throw boundary.deny('unsupported-node-http-agent');
      const headers = [];
      for (const name of request.getRawHeaderNames()) {
        const value = request.getHeader(name);
        for (const entry of Array.isArray(value) ? value : [value]) headers.push([name, String(entry)]);
      }
      if (request.host.replace(/^\[|\]$/g, '') !== boundary.hostname) throw boundary.deny('request-target-denied');
      admission = boundary.admit({
        origin: boundary.target.origin, path: request.path, method: request.method, headers
      });
      if (admission.authorization !== undefined) request.setHeader('Authorization', admission.authorization);
      request.once('close', () => admission.complete());
      request.once('error', error => boundary.recordTransportError(error));
      request.setTimeout(boundary.limits.scenarioTimeoutMs, () => request.destroy(boundary.deny('request-timeout')));
      request.prependOnceListener('response', response => {
        const reject = error => {
          boundary.deny(error.code ?? 'transport-failed');
          response.destroy(error);
          request.destroy(error);
        };
        response.once('error', error => request.destroy(error));
        try { admission.headers(response.statusCode, response.rawHeaders); }
        catch (error) { reject(error); return; }
        response.on('data', chunk => {
          try { admission.data(chunk); } catch (error) { reject(error); }
        });
        response.once('end', () => {
          try { admission.trailers(response.rawTrailers); } catch (error) { reject(error); }
          admission.complete();
        });
      });
    } catch (error) {
      admission?.complete();
      request.destroy(boundary.deny(error.code ?? 'raw-http-header-adaptation-failed'));
    }
  };
  created.subscribe(onCreated);
  http.globalAgent = httpAgent;
  https.globalAgent = httpsAgent;
  return {
    close() {
      closed = true;
      created.unsubscribe(onCreated);
      if (http.globalAgent === httpAgent) http.globalAgent = originalHttp;
      if (https.globalAgent === httpsAgent) https.globalAgent = originalHttps;
      httpAgent.destroy();
      httpsAgent.destroy();
    }
  };
}
