import { z } from "zod";

export const AccessIntentSchema = z.enum(["public", "authenticated", "enterprise", "unspecified"]);
export const AssuranceProfileSchema = z.enum(["comprehensive", "inventory", "ci", "provider", "native"]);
