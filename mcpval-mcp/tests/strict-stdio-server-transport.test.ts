import assert from "node:assert/strict";
import { PassThrough, Writable } from "node:stream";
import test from "node:test";
import { StrictStdioServerTransport } from "../src/strict-stdio-server-transport.js";

function stalledTransport(timeoutMs = 1_000, maximumPendingBytes = 1_024) {
  const input = new PassThrough();
  const frames: string[] = [];
  const callbacks: ((error?: Error | null) => void)[] = [];
  const output = new Writable({
    highWaterMark: 1,
    write(chunk, _encoding, callback) {
      frames.push(chunk.toString());
      callbacks.push(callback);
    },
  });
  const transport = new StrictStdioServerTransport(input, output, { timeoutMs, maximumPendingBytes });
  return { input, output, frames, callbacks, transport };
}

const ping = { jsonrpc: "2.0" as const, method: "ping" };

for (const cause of ["close", "output-close", "error", "timeout", "abort"] as const) {
  test(`pending STDIO sends settle on ${cause}`, { timeout: 2_000 }, async () => {
    const harness = stalledTransport(cause === "timeout" ? 20 : 1_000);
    const { transport, output } = harness;
    const abort = new AbortController();
    await transport.start();
    const first = assert.rejects(transport.send(ping, { signal: abort.signal }));
    const second = assert.rejects(transport.send(ping));
    if (cause === "close") await transport.close();
    if (cause === "output-close") output.destroy();
    if (cause === "error") harness.callbacks[0](new Error("injected write error"));
    if (cause === "abort") abort.abort();
    await Promise.all([first, second]);
    assert.equal(harness.frames.length, 1);
    assert.equal(output.listenerCount("drain"), 0);
    await assert.rejects(transport.send(ping), /closed/);
    await transport.close();
  });
}

test("STDIO serializes complete frames and removes cancelled queued writes", async () => {
  const { transport, frames, callbacks } = stalledTransport();
  await transport.start();
  const before = new AbortController();
  before.abort();
  await assert.rejects(transport.send(ping, { signal: before.signal }), /cancelled/);
  assert.equal(frames.length, 0);
  const first = transport.send(ping);
  const cancel = new AbortController();
  const second = assert.rejects(transport.send({ ...ping, method: "cancelled" }, { signal: cancel.signal }), /cancelled/);
  const third = transport.send({ ...ping, method: "last-€" });
  cancel.abort();
  await second;
  assert.equal(frames.length, 1);
  callbacks[0]();
  await first;
  assert.equal(frames.length, 2);
  callbacks[1]();
  await third;
  assert.deepEqual(frames.map(frame => JSON.parse(frame)), [ping, { ...ping, method: "last-€" }]);
  assert.ok(frames.every(frame => frame.endsWith("\n") && frame.split("\n").length === 2));
  await transport.close();
});

test("STDIO output overflow closes and settles existing sends", async () => {
  const { transport, frames } = stalledTransport(1_000, Buffer.byteLength(JSON.stringify(ping)) + 1);
  await transport.start();
  const first = assert.rejects(transport.send(ping), /closed/);
  await assert.rejects(transport.send(ping), /byte limit/);
  await first;
  assert.equal(frames.length, 1);
});

test("STDIO enforces its per-frame byte cap even when the aggregate queue has room", async () => {
  const input = new PassThrough();
  const frames: Buffer[] = [];
  const output = new Writable({ highWaterMark: 1, write(chunk, _encoding, _callback) { frames.push(chunk); } });
  const frame = { jsonrpc: "2.0" as const, id: 1, result: { text: "€".repeat(32) } };
  const maximumMessageBytes = Buffer.byteLength(JSON.stringify(frame)) + 1;
  const transport = new StrictStdioServerTransport(input, output, {
    timeoutMs: 1_000, maximumMessageBytes, maximumPendingBytes: maximumMessageBytes * 3,
  });
  await transport.start();
  const pending = assert.rejects(transport.send(frame), /closed/);
  await assert.rejects(transport.send({ ...frame, result: { text: `${frame.result.text}x` } }), /output frame.*byte limit/);
  await pending;
  assert.equal(frames.length, 1);
  assert.equal(frames[0].length, maximumMessageBytes);
  assert.equal(output.listenerCount("drain"), 0);
});

test("malformed-input error replies handle write rejection without unhandled promises", async () => {
  const { transport, input } = stalledTransport(1_000, 1);
  let closed = 0;
  transport.onclose = () => { closed++; };
  await transport.start();
  input.write("invalid\n");
  await new Promise<void>(resolve => setImmediate(resolve));
  assert.equal(closed, 1);
  await transport.close();
  assert.equal(closed, 1);
});

test("strict stdio transport decodes UTF-8 split across chunks", async () => {
  const input = new PassThrough();
  const output = new PassThrough();
  const transport = new StrictStdioServerTransport(input, output);
  const received = new Promise<unknown>((resolve) => { transport.onmessage = resolve; });
  await transport.start();
  const frame = Buffer.from('{"jsonrpc":"2.0","method":"ping-€"}\n', "utf8");
  const euroIndex = frame.indexOf(Buffer.from("€", "utf8"));

  input.write(frame.subarray(0, euroIndex + 1));
  input.write(frame.subarray(euroIndex + 1));

  assert.deepEqual(await received, { jsonrpc: "2.0", method: "ping-€" });
  await transport.close();
});

test("strict stdio transport rejects and closes oversized unterminated frame", async () => {
  const input = new PassThrough();
  const output = new PassThrough();
  const transport = new StrictStdioServerTransport(input, output, {
    timeoutMs: 1_000, maximumPendingBytes: 64 * 1024 * 1024, maximumMessageBytes: 64 * 1024 * 1024,
  });
  const error = new Promise<Error>((resolve) => { transport.onerror = resolve; });
  const closed = new Promise<void>((resolve) => { transport.onclose = resolve; });
  await transport.start();

  input.write(Buffer.alloc((1024 * 1024) + 1, 0x61));

  assert.match((await error).message, /exceeds/);
  await closed;
});