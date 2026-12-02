/**
 * MCP Tool definitions for mcpval.
 * Each tool maps to a mcpval CLI command with structured input/output.
 */
import { z } from "zod";
import { config } from "./config.js";
import { CredentialAliasSchema } from "./credential-aliases.js";
import { ContextIdSchema } from "./approved-contexts.js";
import { AccessIntentSchema as AccessIntentValuesSchema, AssuranceProfileSchema } from "./validation-inputs.js";

const ClientProfileIds = [
  "all",
  "claude-code",
  "vscode-copilot-agent",
  "github-copilot-cli",
  "github-copilot-cloud-agent",
  "visual-studio-copilot",
  "claude",
  "vscode",
  "vscode-copilot",
  "copilot-cli",
  "cloud-agent",
  "copilot-cloud-agent",
  "visual-studio",
  "vs-copilot",
] as const;

const RemoteServerTargetSchema = z
  .string()
  .regex(/^(https?:\/\/|wss?:\/\/)\S+$/, "Use an absolute MCP endpoint URL such as https://example.test/mcp or wss://example.test/mcp.")
  .describe("Absolute MCP endpoint URL, for example https://example.test/mcp or wss://example.test/mcp.");

const StdioCommandTargetSchema = z
  .string()
  .regex(/^(?!https?:\/\/)(?!wss?:\/\/)\S(?:.*\S)?$/, "Use a non-empty stdio command such as npx -y @modelcontextprotocol/server-everything.")
  .describe("STDIO command, for example npx -y @modelcontextprotocol/server-everything.");

const BearerTokenSchema = z
  .string()
  .regex(/^\S+$/, "Bearer tokens must not contain whitespace.")
  .describe("Raw bearer token without a Bearer prefix. Prefer credentialAlias: raw tool arguments may be retained in client/model history.");

const McpSpecSchema = z
  .string()
  .regex(/^(latest|\d{4}-\d{2}-\d{2})$/, "Use 'latest' or a dated MCP spec profile such as 2025-11-25.")
  .describe("Target MCP spec profile, either 'latest' or a dated profile such as 2025-11-25.");

const ClientProfileSchema = z
  .enum(ClientProfileIds)
  .describe("Client compatibility profile to evaluate. Use 'all' to run every supported profile.");

const ProtocolEraSchema = z
  .enum(["auto", "legacy", "modern"])
  .describe("Protocol era selection. Use auto unless the target requires an explicit legacy or modern profile.");

const ExtensionIdSchema = z
  .string()
  .min(1)
  .max(256)
  .regex(/^[A-Za-z0-9][A-Za-z0-9._/-]*$/, "Use an MCP extension identifier such as io.modelcontextprotocol/skills.")
  .describe("MCP extension identifier to assess.");

// ─── Input Schemas (Zod) ─────────────────────────────────────

const AccessIntentSchema = AccessIntentValuesSchema
  .default("public")
  .describe("Declared server access intent so the CLI interprets auth expectations correctly.");

const ServerTargetSchema = config.localExecution.enabled
  ? z
      .union([RemoteServerTargetSchema, StdioCommandTargetSchema])
      .describe("MCP server target as an absolute endpoint URL or an explicitly authorized local stdio command.")
  : RemoteServerTargetSchema.describe("MCP server target as an absolute remote endpoint URL. Local command execution is disabled by the operator.");

export const ValidateInputSchema = z.object({
  server: ServerTargetSchema,
  access: AccessIntentSchema.unwrap().optional().describe("Defaults to public without a context. Context calls require explicit access matching the operator approval."),
  contextId: ContextIdSchema.optional(),
  token: BearerTokenSchema.optional(),
  credentialAlias: CredentialAliasSchema.optional(),
  interactive: z.boolean().optional().describe("Allow an interactive auth flow without a context. Context calls cannot override operator configuration."),
  mcpspec: McpSpecSchema.optional(),
  protocolEra: ProtocolEraSchema.optional(),
  policy: z.enum(["advisory", "balanced", "strict"]).optional().describe("Host-side gating mode. Does not change raw findings."),
  assurance: AssuranceProfileSchema.optional().describe("Defaults to comprehensive without a context; a context selects its approved scope. Native requires an operator-approved HTTPS context with Standard/Elevated admission and is not full MCP/security certification. Use the CLI for reviewed native STDIO runs. Comprehensive fails closed without required admission/evidence. Select inventory explicitly for Safe discovery."),
  clientProfile: z.array(ClientProfileSchema).optional().describe("Optional client compatibility profiles to evaluate. Omit to use the CLI default host set."),
  extension: z.array(ExtensionIdSchema).max(16).optional().describe("Optional MCP extension IDs to assess. Active probes remain constrained by the wrapper's safe execution mode."),
  reportDetail: z.enum(["full", "minimal"]).optional().describe("Detail level for temporary CLI human artifacts. The wrapper returns canonical JSON evidence rather than embedding large HTML reports in model context."),
  verbose: z.boolean().optional().describe("Include detailed output without a context."),
});

export const HealthCheckInputSchema = z.object({
  server: ServerTargetSchema,
  access: AccessIntentSchema,
  token: BearerTokenSchema.optional(),
  credentialAlias: CredentialAliasSchema.optional(),
  interactive: z.boolean().default(false).describe("Allow the CLI to trigger an interactive auth flow when supported."),
  protocolEra: ProtocolEraSchema.optional(),
});

export const DiscoverInputSchema = z.object({
  server: ServerTargetSchema,
  access: AccessIntentSchema,
  token: BearerTokenSchema.optional(),
  credentialAlias: CredentialAliasSchema.optional(),
  interactive: z.boolean().default(false).describe("Allow the CLI to trigger an interactive auth flow when supported."),
  protocolEra: ProtocolEraSchema.optional(),
  format: z.enum(["json", "yaml", "table"]).default("json").describe("json returns native capabilities in structuredContent.result; yaml and table retain textual output."),
});

// ─── Tool Metadata ───────────────────────────────────────────

export const tools = [
  {
    name: "validate",
    description:
      "Evaluate an MCP server using typed evidence claims, independent core conformance, security assurance, operational readiness, and explicit certificate eligibility. " +
      "Tests JSON-RPC compliance, security controls, error behavior, and schema quality without averaging them into one trust score.",
    inputSchema: ValidateInputSchema,
  },
  {
    name: "health_check",
    description:
      "Quick connectivity check on an MCP server. " +
      "Checks version-appropriate MCP discovery or initialization and returns the native health object in structuredContent.result.",
    inputSchema: HealthCheckInputSchema,
  },
  {
    name: "discover",
    description:
      "Discover the capabilities of an MCP server — lists tools, resources, and prompts it exposes.",
    inputSchema: DiscoverInputSchema,
  },
] as const;
