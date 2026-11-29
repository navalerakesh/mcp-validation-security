import { z } from "zod";
import { parseUniqueJson } from "./unique-json.js";

export const CredentialAliasSchema = z.string().max(64).regex(/^[A-Za-z0-9][A-Za-z0-9._-]*$/)
  .describe("Operator-configured credential alias bound to this exact HTTPS endpoint. Prefer this to a raw token; do not combine both.");

const referenceSchema = z.object({
  target: z.string().max(2048),
  environmentVariable: z.string().max(128).regex(/^[A-Za-z_][A-Za-z0-9_]*$/),
}).strict();

export type CredentialAliases = Readonly<Record<string, Readonly<z.infer<typeof referenceSchema>>>>;

export function normalizeCredentialTarget(target: string): string | undefined {
  if (target.length > 2048 || !/^https:\/\/[^/]/i.test(target) || /[\s\\#\u0000-\u001f\u007f]/.test(target))
    return undefined;
  try {
    const url = new URL(target);
    if (url.protocol !== "https:" || url.username || url.password || target.slice(8).split(/[/?]/, 1)[0].includes("@"))
      return undefined;
    return url.href;
  } catch { return undefined; }
}

export function parseCredentialAliases(raw: string | undefined): CredentialAliases {
  if (raw === undefined) return Object.freeze({});
  try {
    if (Buffer.byteLength(raw, "utf8") > 32 * 1024) throw new Error();
    const parsed = parseUniqueJson(raw, 2);
    if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) throw new Error();
    const entries = Object.entries(parsed);
    if (entries.length > 32) throw new Error();
    const aliases: Record<string, Readonly<z.infer<typeof referenceSchema>>> = Object.create(null);
    for (const [alias, value] of entries) {
      CredentialAliasSchema.parse(alias);
      const reference = referenceSchema.parse(value);
      const target = normalizeCredentialTarget(reference.target);
      if (!target) throw new Error();
      aliases[alias] = Object.freeze({ target, environmentVariable: reference.environmentVariable });
    }
    return Object.freeze(aliases);
  } catch {
    throw new Error("MCPVAL_CREDENTIAL_ALIASES must be a bounded object of unique aliases with exact HTTPS targets and environment-variable references.");
  }
}

export function resolveCredential(
  input: { server: string; token?: string; credentialAlias?: string },
  aliases: CredentialAliases,
  environment: NodeJS.ProcessEnv = process.env,
): { token?: string } | { code: string; message: string } {
  if (input.credentialAlias === undefined) return { token: input.token };
  if (input.token !== undefined)
    return { code: "CREDENTIAL_ARGUMENT_CONFLICT", message: "Supply either token or credentialAlias, never both." };
  if (!Object.hasOwn(aliases, input.credentialAlias))
    return { code: "CREDENTIAL_ALIAS_UNKNOWN", message: "The requested credential alias is not configured." };
  const reference = aliases[input.credentialAlias];
  if (normalizeCredentialTarget(input.server) !== reference.target)
    return { code: "CREDENTIAL_ALIAS_TARGET_MISMATCH", message: "The credential alias does not authorize this exact HTTPS endpoint." };
  const token = environment[reference.environmentVariable];
  if (!token || token.length > 8192 || !/^\S+$/.test(token))
    return { code: "CREDENTIAL_ALIAS_UNAVAILABLE", message: "The configured credential alias has no available valid token." };
  return { token };
}
