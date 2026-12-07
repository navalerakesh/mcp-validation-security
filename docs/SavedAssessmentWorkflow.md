# Saved assessment workflow

## Availability and scope

This is a **3.3.1 candidate** contract. Published 3.3.0 supports one positive
scenario per tool and read-only scalar assertions, not the multi-case workflow
described here. Check the installed configuration schema for `assessmentPlan`;
matching package version text alone does not identify an unreleased candidate.

### Inspect the observed tool contract first

For an approved HTTP target, use the candidate's `discover --output-format json`
command before authoring inputs. `supportedTools` retains observed `inputSchema`,
`outputSchema` and `annotations` objects. These are untrusted server declarations,
not schema-validation results, verified read-only behavior or permission to call.
No referenced schemas are fetched and discovery does not invoke tools.

`metadataAvailability` distinguishes `observed`, `missing`, `invalidShape` and
`withheld` for each field in structured output. `missing` means absent from the observed listing, not
proof that another page or authorization context has no metadata. `withheld` means the complete object could not be retained safely under the available
credential context; no redacted executable schema is substituted. Endpoint
private components or unavailable interactive credentials also cause metadata
withholding. Use an approved explicit credential reference and inspect private
target documentation rather than treating null as an empty schema.
Known request-cookie values are inspected individually, including quoted and
duplicate values from both configured header locations. Malformed or unsupported
compound-cookie syntax makes retention unavailable rather than guessing how
the target interprets it.
JSON/structured discovery carries these objects; table/YAML views remain summaries.
For STDIO, use the existing validation catalog route rather than HTTP discovery.

Private journals require an existing private directory outside report output:
mode `0700` on Linux/macOS, or a local Windows NTFS directory owned by the current
user with inheritance disabled and only that user's explicit full-control ACL.
Provision a new directory with this protection; the validator never repairs
permissions on user directories. Windows journals are atomically created with a
protected current-user-only ACL and verified through both the creation handle and
a reopened read handle before any private record or target contact. Windows network
or unsupported storage, mapped-drive aliases (including `SUBST`), reparse/symbolic-link paths, unsafe ACLs and inaccessible
locations fail closed. Existing journals are never overwritten or replayed.
Windows path aliases are rejected before full-path normalization can erase them,
for both private journals and public output locations.
An opened journal admits exactly one engine run, including failed or cancelled
runs; it cannot authorize a subsequent or concurrent run within the same process.
Windows native qualification must pass on a hosted Windows runner; compilation
on another OS is not qualification. Ordinary no-plan validation is unchanged.

A saved plan is a bounded set of approved `tools/call` cases. It is not arbitrary
code, a general-purpose workflow engine, an independent security observer or
permission to execute every discovered tool. It keeps protocol completion,
operator expectations and target-reported effects separate.

## What the operator supplies

| Input | Purpose |
| --- | --- |
| Target and authentication | Exact endpoint/STDIO command and secret references; never credential values in a report |
| Named cases | One stable ID per case, exact tool name and reviewed literal arguments |
| Dependencies and bindings | Earlier case IDs and explicit typed result pointers; no dynamic target/tool routing |
| Expected outcomes | Successful completion or a completed application error; RPC/transport failures are not successful application-error tests |
| Ownership checks | A create operation's run marker and a read-back check before subsequent mutations |
| Cleanup and verification | Explicit approved operations tied to the created object; cleanup success needs its own verification |
| Private journal | New absolute path in an owner-only directory, separate from public report artifacts |
| Budgets | Request, concurrency, per-request and total-run limits |

Use an isolated project or disposable objects. Credentials establish access, not
permission for arbitrary effects or independent proof of authorization controls.
Do not use production customer objects as synthetic fixtures.

## Private configuration

The plan is under `validation.categories.tools.assessmentPlan`.
It cannot be combined with legacy `customScenarios` or `specificTools`.
Cases use declaration order and explicit backward dependencies; duplicate IDs,
forward references and cycles are rejected rather than guessed.

The following is a complete **candidate configuration for the owned local
fixture**, not a recipe for an arbitrary production server. It creates one
fixture object, verifies ownership, updates and checks its value, closes it,
and verifies cleanup. Replace the journal path with a new absolute path in
your private directory before running.

```json
{
  "assurance": { "profile": "inventory" },
  "execution": {
    "mode": "elevated", "confirmElevatedRisk": true,
    "maxRequests": 30, "maxConcurrency": 1, "timeoutSeconds": 30
  },
  "validation": {
    "categories": {
      "protocol": {
        "testJsonRpcCompliance": false, "testMessageFormat": false,
        "testNotifications": false
      },
      "prompts": { "testPromptExecution": false },
      "resources": { "testResourceReading": false, "testSubscriptions": false },
      "security": {
        "testInputValidation": false, "testMalformedMessages": false,
        "testInjectionAttacks": false, "testAuthenticationBypass": false
      },
      "performance": {
        "testConcurrentRequests": false, "testResponseTimes": false,
        "testThroughput": false
      },
      "errorHandling": {
        "testInvalidMethods": false, "testMalformedJson": false,
        "testConnectionInterruption": false, "testTimeoutHandling": false,
        "testGracefulDegradation": false
      },
      "tools": {
        "testParameterValidation": false,
        "assessmentPlan": {
          "revision": "1.0.0",
          "recoveryJournalPath": "/absolute/private/run/recovery.jsonl",
          "cases": [
            {
              "id": "create", "toolName": "issue_write", "operation": "Create",
              "arguments": {
                "method": "create", "owner": "approved-owner",
                "repo": "approved-repository", "value": "initial"
              },
              "runOwnerArgument": "title", "resultSource": "text-content-json",
              "ownedIdentity": {
                "scopeArguments": ["owner", "repo"],
                "output": {
                  "caseId": "create", "pointer": "/url", "type": "integer",
                  "urlPathInteger": {
                    "expectedOrigin": "https://example.test",
                    "pathPrefix": "/approved-owner/approved-repository/issues/"
                  }
                }
              }
            },
            {
              "id": "verify-created", "toolName": "issue_read", "operation": "Read",
              "arguments": {
                "method": "get", "owner": "approved-owner", "repo": "approved-repository"
              },
              "dependsOn": ["create"], "ownedBy": "create",
              "identityArgument": "issue_number", "resultSource": "text-content-json",
              "bindings": {
                "issue_number": {
                  "caseId": "create", "pointer": "/url", "type": "integer",
                  "urlPathInteger": {
                    "expectedOrigin": "https://example.test",
                    "pathPrefix": "/approved-owner/approved-repository/issues/"
                  }
                }
              },
              "verifyRunOwnerPointer": "/title",
              "assertion": { "pointer": "/value", "expected": "initial" }
            },
            {
              "id": "update", "toolName": "issue_write", "operation": "Update",
              "arguments": {
                "method": "update", "owner": "approved-owner",
                "repo": "approved-repository", "value": "updated"
              },
              "dependsOn": ["create", "verify-created"], "ownedBy": "create",
              "identityArgument": "issue_number", "resultSource": "text-content-json",
              "bindings": {
                "issue_number": {
                  "caseId": "create", "pointer": "/url", "type": "integer",
                  "urlPathInteger": {
                    "expectedOrigin": "https://example.test",
                    "pathPrefix": "/approved-owner/approved-repository/issues/"
                  }
                }
              }
            },
            {
              "id": "verify-updated", "toolName": "issue_read", "operation": "Read",
              "arguments": {
                "method": "get", "owner": "approved-owner", "repo": "approved-repository"
              },
              "dependsOn": ["create", "update"], "ownedBy": "create",
              "identityArgument": "issue_number", "resultSource": "text-content-json",
              "bindings": {
                "issue_number": {
                  "caseId": "create", "pointer": "/url", "type": "integer",
                  "urlPathInteger": {
                    "expectedOrigin": "https://example.test",
                    "pathPrefix": "/approved-owner/approved-repository/issues/"
                  }
                }
              },
              "assertion": { "pointer": "/value", "expected": "updated" }
            },
            {
              "id": "cleanup", "toolName": "issue_write", "operation": "Cleanup",
              "arguments": {
                "method": "cleanup", "owner": "approved-owner", "repo": "approved-repository"
              },
              "dependsOn": ["create"], "ownedBy": "create",
              "identityArgument": "issue_number", "resultSource": "text-content-json",
              "bindings": {
                "issue_number": {
                  "caseId": "create", "pointer": "/url", "type": "integer",
                  "urlPathInteger": {
                    "expectedOrigin": "https://example.test",
                    "pathPrefix": "/approved-owner/approved-repository/issues/"
                  }
                }
              }
            },
            {
              "id": "verify-cleanup", "toolName": "issue_read", "operation": "VerifyCleanup",
              "arguments": {
                "method": "get", "owner": "approved-owner", "repo": "approved-repository"
              },
              "dependsOn": ["create", "cleanup"], "ownedBy": "create",
              "identityArgument": "issue_number", "resultSource": "text-content-json",
              "bindings": {
                "issue_number": {
                  "caseId": "create", "pointer": "/url", "type": "integer",
                  "urlPathInteger": {
                    "expectedOrigin": "https://example.test",
                    "pathPrefix": "/approved-owner/approved-repository/issues/"
                  }
                }
              },
              "assertion": { "pointer": "/state", "expected": "closed" }
            }
          ]
        }
      }
    }
  }
}
```

For another deployment, tool names, arguments, ownership fields, response
pointers and cleanup semantics must match that deployment. A create case requires
`ownedIdentity`, ownership read-back, cleanup and cleanup verification. Each
owned case repeats the exact identity binding and fixes the creator's declared
scope arguments; returned values cannot switch the repository or account.
The explicit URL extraction accepts only the configured HTTPS origin/path
followed by a positive integer. It does not fetch a URL or interpret a database
ID as an issue number.

`runOwnerArgument` names an argument the server already supports. MCPVal injects
a fresh private run marker there. It must not overwrite a literal argument or
binding. A target that has no suitable retained marker needs a different approved
fixture or integration; adding fictional fields is not validation.

`resultSource` is `result` for the completed RPC result. The explicit
`text-content-json` alternative decodes the supported bounded JSON-text result
shape; it does not evaluate expressions or parse arbitrary prose automatically.
Bindings copy only an approved scalar into an approved argument. A response
cannot change the tool, endpoint or literal authorization context.

An assertion uses the existing pointer/scalar equality rules: missing is not
null, types matter, and a wrong value fails only the operator objective. A
read-back observation from the target is not an independently observed effect.

## Planning and execution

Saved writes require **Elevated** admission with explicit risk confirmation;
Standard admits read-only plans, not create/update/cleanup. Selecting
`inventory` here limits the assurance claim; it does not disable admitted calls.
Saved plans reject endpoint user-info, queries and fragments before contact
rather than rewrite the target. Use approved credential references or headers.

Use the candidate's command/schema contracts and configuration-selected mode:

```bash
"$MCPVAL_CLI" config-schema --commands
"$MCPVAL_CLI" config-schema
"$MCPVAL_CLI" validate --server "$APPROVED_TARGET" \
  --config "$PRIVATE_CONFIG" --assurance inventory \
  --dry-run --output-format json
```

Inspect the plan and preparation diagnostics before running. Planning exit `0`
means a plan was produced, not that the target passed or the setup is executable.
Native/comprehensive profiles must not silently omit broad required probes to
accommodate an exact-input plan. The explicitly narrow functional route does
not issue a comprehensive assurance conclusion.

Configure only the separately approved functional work; do not enable unrelated
security/error/load probes just because the execution mode is Standard.
Then run the approved configuration with retained artifacts:

```bash
"$MCPVAL_CLI" validate --server "$APPROVED_TARGET" \
  --config "$PRIVATE_CONFIG" --assurance inventory \
  --output "$REPORT_DIRECTORY"
```

For HTTPS authentication, use the environment-backed `tokenRef` pattern in the
[Quick Start](../QUICKSTART.md#3-validate-an-authenticated-server). Do not copy
Copilot credentials into JSON. CI must provision its own approved secret.

### First complete run without production access

From a built candidate source checkout, use Node 24 and the maintained
[owned fixture](../Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-assessment.cjs).
STDIO executes local code with your privileges; inspect the fixture first.
It writes only its supplied state/audit files and does not contact GitHub.

```bash
MCPVAL_CLI="$PWD/Mcp.Benchmark.CLI/bin/Debug/net8.0/mcpval"
FIXTURE="$PWD/Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-assessment.cjs"
WORK="$(mktemp -d)"
WORK="$(cd "$WORK" && pwd -P)"
mkdir -m 700 "$WORK/private"
PRIVATE_CONFIG="$WORK/private/config.json"
REPORT_DIRECTORY="$WORK/reports"
```

Save the complete JSON above as `$PRIVATE_CONFIG`, set `recoveryJournalPath`
to `$WORK/private/recovery.jsonl` (the expanded absolute path, not the literal
variable name), then restrict access and run:

```bash
chmod 600 "$PRIVATE_CONFIG"
APPROVED_TARGET="node \"$FIXTURE\" \"$WORK/private/state.json\" \"$WORK/private/audit.jsonl\" complete"
"$MCPVAL_CLI" validate --server "$APPROVED_TARGET" --config "$PRIVATE_CONFIG" \
  --protocol-era modern --mcpspec 2026-07-28 --dry-run --output-format json
"$MCPVAL_CLI" validate --server "$APPROVED_TARGET" --config "$PRIVATE_CONFIG" \
  --protocol-era modern --mcpspec 2026-07-28 --output "$REPORT_DIRECTORY"
```

Expected: exit `0`, six satisfied case observations, no outstanding cleanup,
and fixture state `closed`. Open the generated HTML and canonical result JSON
under `$REPORT_DIRECTORY`; the private audit should contain exactly six tool
calls. This is functional fixture qualification, not comprehensive compliance
or independent security assurance.

For a deliberate failing control, use a **new work directory and journal**, and
change only the `verify-updated` assertion's expected value to `wrong-value`.
Expect exit `1`, a failed operator assertion and retained successful cleanup.
Restore the reviewed expected value and run with another new journal; never
delete an unresolved journal merely to bypass restart refusal.

The plan deliberately excludes load testing. Saved plans do not admit concurrent
or subsequent catalog load in the same run. Use a separate approved performance
configuration for catalog/request measurements; these are not business-operation
capacity measurements, and must not repeat writes implicitly.

## Cancellation, effects and recovery

Explicit cancellation stops **new dispatch**: no retries, dependent calls,
verification reads or cleanup are started afterward. A previously dispatched
request can still complete; its response is processed only within bounded
shutdown time. No conclusive response from a dispatched write means an uncertain
effect, not failure with no side effects.

The private journal is written before dispatch and retains case transitions,
target/plan binding and recovery material. Public results retain case identities,
outcomes, effect classifications and outstanding-cleanup indicators, not private
arguments, object IDs or run markers.

An existing journal is never replayed or overwritten by starting the plan again.
Restarting the CLI does not resume mutations or cleanup. Keep the original
configuration, journal and public result together under their appropriate access
controls.

Recovery requires separate operator approval:

1. Confirm the original target/configuration and journal binding.
2. Identify confirmed and uncertain writes and outstanding cleanup.
3. For uncertain writes, perform a separately approved identity/state check
   before any cleanup mutation. Do not blindly resend creation.
4. Approve only the original run-owned object and exact cleanup operation.
5. Verify cleanup and retain the recovery evidence.

During ordinary completion or handled failure, already-admitted cleanup remains
eligible while the run has authority and budget. A cleanup timeout, unavailable
object identity or failed verification remains visible for operator recovery.
The current candidate does not supply an automatic recovery executor.

## Qualification boundary

The owned fixture matrix exercises complete execution, failed assertions,
invalid bindings, malformed text, expected application errors versus RPC errors,
budget/timeout interruption and three explicit-cancellation boundaries.
The tests prove public redaction and no automatic replay of an existing journal.
They do not establish complete security, workload capacity or all-platform
qualification.

The CLI is the implementation owner. The Action and approved-context wrapper
must be qualified against the matching candidate before claiming their complete
workflow support. The wrapper's existing HTTPS/operator-context boundary is not
expanded to arbitrary agent-provided local commands or private state paths.
