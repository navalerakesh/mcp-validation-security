import { createRequire } from 'node:module';
import { join } from 'node:path';
import { createRequestBoundary } from './boundary.mjs';
import { RESPONSE_HEADER_BYTES } from './policy.mjs';

export async function createGovernedDispatcher(options) {
  const require = createRequire(join(options.installationRoot, 'package.json'));
  const { Dispatcher, Agent } = require('undici');
  const boundary = options.boundary ?? await createRequestBoundary(options);
  const agent = new Agent({
    connections: boundary.limits.maxConcurrency, pipelining: 1,
    maxHeaderSize: RESPONSE_HEADER_BYTES,
    headersTimeout: boundary.limits.scenarioTimeoutMs,
    bodyTimeout: boundary.limits.scenarioTimeoutMs,
    connect: { timeout: boundary.limits.scenarioTimeoutMs, lookup: boundary.lookup, ...boundary.tlsOptions }
  });
  class GovernedDispatcher extends Dispatcher {
    dispatch(options, handler) {
      let admission;
      let completed = false;
      let abort;
      const finish = () => {
        if (!completed) { completed = true; admission?.complete(); }
      };
      const rejectResponse = error => {
        boundary.deny(error.code ?? 'transport-failed');
        if (!completed) {
          finish();
          // Native fetch may still be constructing its body stream in onData.
          setImmediate(() => handler.onError(error));
        }
        abort?.(error);
      };
      try {
        const headers = [];
        if (Array.isArray(options.headers)) {
          for (let index = 0; index < options.headers.length; index += 2) {
            headers.push([String(options.headers[index]), String(options.headers[index + 1])]);
          }
        } else {
          for (const [name, value] of Object.entries(options.headers ?? {})) {
            if (Array.isArray(value)) for (const entry of value) headers.push([name, String(entry)]);
            else headers.push([name, String(value)]);
          }
        }
        admission = boundary.admit({ origin: options.origin, path: options.path, method: options.method, headers });
        if (admission.authorization !== undefined) headers.push(['Authorization', admission.authorization]);
        return agent.dispatch({ ...options, headers: headers.flat(), maxRedirections: 0 }, {
          onConnect(callback, context) { abort = callback; handler.onConnect(callback, context); },
          onHeaders(status, rawHeaders, resume, statusText) {
            try { admission.headers(status, rawHeaders); return handler.onHeaders(status, rawHeaders, resume, statusText); }
            catch (error) { rejectResponse(error); return false; }
          },
          onData(chunk) {
            try { admission.data(chunk); return handler.onData(chunk); }
            catch (error) { rejectResponse(error); return false; }
          },
          onComplete(trailers) {
            if (completed) return;
            try { admission.trailers(trailers); }
            catch (error) { rejectResponse(error); return; }
            finish();
            handler.onComplete(trailers);
          },
          onError(error) {
            if (completed) return;
            finish();
            boundary.recordTransportError(error);
            handler.onError(error);
          }
        });
      } catch (error) {
        finish();
        const safeError = boundary.deny(error.code ?? 'transport-failed');
        queueMicrotask(() => handler.onError(safeError));
        return false;
      }
    }
    get boundary() { return boundary; }
    get violation() { return boundary.violation; }
    async close() { await agent.destroy(); }
    async destroy(error) { await agent.destroy(error); }
  }
  return new GovernedDispatcher();
}
