const valuedOptions = [
  "--config", "--output", "--server", "--access", "--assurance", "--validation-id", "--policy", "--mode",
  "--conformance-results", "--collect-conformance", "--identity-baseline", "--provider-harness",
  "--provider-authorization-key", "--mcpspec", "--protocol-era", "--report-detail", "--client-profile",
  "--extension", "--output-format", "--format", "--timeout", "--mock-layout", "--mock-exit-code",
];
const options = [
  ...valuedOptions.map(name => ({ name, aliases: [] as string[], arity: { minimum: 1, maximum: 1 } })),
  ...["--interactive", "--sign-attestation", "-v"].map(name =>
    ({ name, aliases: [] as string[], arity: { minimum: 0, maximum: 0 } })),
];

export function fixtureCommandManifest() {
  return {
    documentType: "mcpval.command-manifest", documentSchemaVersion: "1.0.0",
    rootOptions: [
      { name: "--version", aliases: [], arity: { minimum: 0, maximum: 0 } },
      { name: "--help", aliases: ["-?", "-h", "/?", "/h"], arity: { minimum: 0, maximum: 0 } },
    ],
    commands: ["validate", "health-check", "discover"].map(name => ({
      name, options: structuredClone(options),
    })),
  };
}

export const commandManifestScript = `
if (args[0] === "config-schema" && args[1] === "--commands") {
  process.stdout.write(${JSON.stringify(JSON.stringify(fixtureCommandManifest()))});
  process.exit(0);
}
`;
