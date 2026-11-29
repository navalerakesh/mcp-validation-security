import process from "node:process";
import type { Readable, Writable } from "node:stream";
import { StringDecoder } from "node:string_decoder";
import type { Transport, TransportSendOptions } from "@modelcontextprotocol/sdk/shared/transport.js";
import { ErrorCode, JSONRPCMessageSchema, type JSONRPCMessage } from "@modelcontextprotocol/sdk/types.js";
import { config } from "./config.js";

type JsonRpcId = string | number;
const maximumFrameBytes = 1024 * 1024;

interface PendingWrite {
  line: string;
  bytes: number;
  finish: (error?: Error) => void;
}

export class StrictStdioServerTransport implements Transport {
  onclose?: () => void;
  onerror?: (error: Error) => void;
  onmessage?: <T extends JSONRPCMessage>(message: T) => void;
  sessionId?: string;

  private buffer = "";
  private readonly decoder = new StringDecoder("utf8");
  private started = false;
  private closed = false;
  private readonly writes: PendingWrite[] = [];
  private pendingBytes = 0;

  constructor(
    private readonly stdin: Readable = process.stdin,
    private readonly stdout: Writable = process.stdout,
    private readonly limits: { timeoutMs: number; maximumPendingBytes: number; maximumMessageBytes?: number } = {
      timeoutMs: config.stdioWriteTimeoutMs,
      maximumPendingBytes: config.maximumPendingStdioBytes,
      maximumMessageBytes: config.maximumStdioMessageBytes,
    },
  ) {}

  async start(): Promise<void> {
    if (this.started || this.closed) {
      throw new Error("StrictStdioServerTransport already started.");
    }

    this.started = true;
    this.stdin.on("data", this.handleData);
    this.stdin.on("error", this.handleError);
    this.stdin.on("close", this.handleClose);
    this.stdin.on("end", this.handleClose);
    this.stdout.on("error", this.handleError);
    this.stdout.on("close", this.handleClose);
  }

  async send(message: JSONRPCMessage, options?: TransportSendOptions & { signal?: AbortSignal }): Promise<void> {
    await this.writeMessage(message, options?.signal);
  }

  async close(): Promise<void> {
    if (this.closed) return;
    this.closed = true;
    this.stdin.off("data", this.handleData);
    this.stdin.off("error", this.handleError);
    this.stdin.off("close", this.handleClose);
    this.stdin.off("end", this.handleClose);
    this.stdout.off("close", this.handleClose);
    // A pending write callback can emit an error after close; keep its error observer.
    for (const write of [...this.writes]) write.finish(new Error("STDIO transport closed."));
    this.started = false;
    this.buffer = "";
    this.decoder.end();
    this.onclose?.();
  }

  private readonly handleData = (chunk: Buffer | string): void => {
    this.buffer += typeof chunk === "string" ? chunk : this.decoder.write(chunk);

    while (true) {
      const newlineIndex = this.buffer.indexOf("\n");
      if (newlineIndex < 0) {
        if (Buffer.byteLength(this.buffer, "utf8") > maximumFrameBytes) {
          this.rejectOversizedFrame();
        }
        return;
      }

      const line = this.buffer.slice(0, newlineIndex).replace(/\r$/, "");
      this.buffer = this.buffer.slice(newlineIndex + 1);
      if (Buffer.byteLength(line, "utf8") > maximumFrameBytes) {
        this.rejectOversizedFrame();
        return;
      }
      this.processLine(line);
    }
  };

  private rejectOversizedFrame(): void {
    const error = new Error(`STDIO JSON-RPC frame exceeds ${maximumFrameBytes} bytes.`);
    this.buffer = "";
    this.onerror?.(error);
    this.respondWithError(ErrorCode.InvalidRequest, "Invalid Request", undefined, true);
  }

  private readonly handleError = (error: Error): void => {
    if (this.closed) return;
    this.onerror?.(error);
    void this.close();
  };

  private readonly handleClose = (): void => {
    void this.close();
  };

  private processLine(line: string): void {
    let parsed: unknown;

    try {
      parsed = JSON.parse(line);
    } catch {
      this.respondWithError(ErrorCode.ParseError, "Parse error", undefined);
      return;
    }

    const message = JSONRPCMessageSchema.safeParse(parsed);
    if (!message.success) {
      this.respondWithError(ErrorCode.InvalidRequest, "Invalid Request", getRequestId(parsed));
      return;
    }

    this.onmessage?.(message.data);
  }

  private respondWithError(code: ErrorCode, message: string, id: JsonRpcId | undefined, close = false): void {
    void this.writeError(code, message, id).then(
      () => { if (close) void this.close(); },
      () => { void this.close(); },
    );
  }

  private async writeError(code: ErrorCode, message: string, id: JsonRpcId | undefined): Promise<void> {
    await this.writeMessage({
      jsonrpc: "2.0",
      ...(id !== undefined ? { id } : {}),
      error: { code, message },
    });
  }

  private async writeMessage(message: unknown, signal?: AbortSignal): Promise<void> {
    if (this.closed) throw new Error("STDIO transport closed.");
    if (!this.started) throw new Error("STDIO transport is not started.");
    if (signal?.aborted) throw new Error("STDIO send cancelled before write.");
    const line = `${JSON.stringify(message)}\n`;
    const bytes = Buffer.byteLength(line, "utf8");
    if (bytes > (this.limits.maximumMessageBytes ?? config.maximumStdioMessageBytes)) {
      const error = new Error("STDIO output frame exceeded the configured byte limit.");
      this.handleError(error);
      throw error;
    }
    if (bytes > this.limits.maximumPendingBytes - this.pendingBytes) {
      const error = new Error("STDIO pending output exceeded the configured byte limit.");
      this.handleError(error);
      throw error;
    }
    await new Promise<void>((resolve, reject) => {
      let finished = false;
      const onAbort = () => {
        if (this.writes[0] === pending) this.handleError(new Error("STDIO active send cancelled."));
        else pending.finish(new Error("STDIO queued send cancelled."));
      };
      const timer = setTimeout(() => this.handleError(new Error("STDIO output timed out.")), this.limits.timeoutMs);
      const pending: PendingWrite = {
        line, bytes,
        finish: error => {
          if (finished) return;
          finished = true;
          clearTimeout(timer);
          signal?.removeEventListener("abort", onAbort);
          const index = this.writes.indexOf(pending);
          this.writes.splice(index, 1);
          this.pendingBytes -= bytes;
          if (error) reject(error);
          else resolve();
          if (index === 0 && !this.closed) this.flush();
        },
      };
      this.pendingBytes += bytes;
      this.writes.push(pending);
      signal?.addEventListener("abort", onAbort, { once: true });
      if (signal?.aborted) onAbort();
      else if (this.writes.length === 1) this.flush();
    });
  }

  private flush(): void {
    const pending = this.writes[0];
    if (!pending || this.closed) return;
    let returned = false;
    let completed = false;
    let drained = false;
    const settle = () => {
      if (returned && completed && drained) {
        this.stdout.off("drain", onDrain);
        pending.finish();
      }
    };
    const onDrain = () => { drained = true; settle(); };
    const finish = pending.finish;
    pending.finish = error => {
      this.stdout.off("drain", onDrain);
      finish(error);
    };
    this.stdout.once("drain", onDrain);
    try {
      const accepted = this.stdout.write(pending.line, error => {
        if (error) { this.handleError(new Error("STDIO output write failed.")); return; }
        completed = true;
        settle();
      });
      drained ||= accepted;
      returned = true;
      settle();
    } catch {
      this.handleError(new Error("STDIO output write failed."));
    }
  }
}

function getRequestId(value: unknown): JsonRpcId | undefined {
  if (!value || typeof value !== "object") {
    return undefined;
  }

  const id = (value as { id?: unknown }).id;
  return typeof id === "string" || typeof id === "number" ? id : undefined;
}