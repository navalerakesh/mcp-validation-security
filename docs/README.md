# MCP Validator Documentation

This directory contains the durable product, architecture, and contributor documentation for MCP Validator. Start with the user guides, then move into the design references when you need implementation detail.

## Start Here

| Document | Purpose |
| --- | --- |
| [OrganizationGradeConfidence.md](OrganizationGradeConfidence.md) | Current organization-grade confidence scope, evidence chain, reproducible proof, and explicit limits |
| [../README.md](../README.md) | Product overview, installation options, command summary, and package links |
| [../QUICKSTART.md](../QUICKSTART.md) | Fast path from installation to the first validation run |
| [Troubleshooting.md](Troubleshooting.md) | Common operational failures and the fastest remediation path |
| [FeatureMatrix.md](FeatureMatrix.md) | Current command surface, transport support, artifact set, and known limitations |
| [Reporting.md](Reporting.md) | Canonical artifacts, HTML reading order, outcome semantics, offline rendering, and safe sharing |
| [Assessment setup](../Mcp.Benchmark.CLI/README.md#choose-report-detail-and-assessment-scope-separately) | Full detail versus active/comprehensive scope, prerequisite collection and reproducible owned examples |
| [AssessmentIntegration.md](AssessmentIntegration.md) | Fixture preparation, independent identity observers, external workflow/workload supplements and attainable assessment scope |
| [ProtocolCoverageMatrix.md](ProtocolCoverageMatrix.md) | Exact revision/transport/feature behavioral coverage and known limits |
| [OfficialConformanceAndExtensions.md](OfficialConformanceAndExtensions.md) | Official conformance wrapper contract plus Apps/Skills execution and evidence boundaries |
| [AuthenticationCoverage.md](AuthenticationCoverage.md) | Credential acquisition, registration, conformance evidence, and explicit authentication limits |
| [ReleaseVerification.md](ReleaseVerification.md#candidate-operator-journey) | Candidate install, published-to-candidate migration, channel reconciliation and independent acceptance gates |
| [CalibrationMethodology.md](CalibrationMethodology.md) | Versioned scoring policy, calibration corpus, mutation threshold, and false-positive/negative limits |
| [../CHANGELOG.md](../CHANGELOG.md) | Release-facing history for behavior, packaging, and reporting changes |

## Product And Operations

| Document | Purpose |
| --- | --- |
| [Resources/GitHub-MCP-Remote-Run.md](Resources/GitHub-MCP-Remote-Run.md) | Representative remote validation run and artifact walkthrough |
| [Resources/LiveCertificate-1.1.25-MicrosoftLearn.md](Resources/LiveCertificate-1.1.25-MicrosoftLearn.md) | Historical V1 Microsoft Learn interoperability and artifact-integrity evidence |
| [../SECURITY.md](../SECURITY.md) | Vulnerability reporting process and safe usage guidance |
| [../mcpval-mcp/README.md](../mcpval-mcp/README.md) | Local STDIO wrapper package for MCP-compatible desktop tooling |

## Architecture And Design

| Document | Purpose |
| --- | --- |
| [Design/Architecture.md](Design/Architecture.md) | High-level system boundaries, runtime flow, run-state diagram, and artifact model |
| [Design/ComponentDesign.md](Design/ComponentDesign.md) | Component ownership and interaction model across projects |
| [Design/ReportQualityStandard.md](Design/ReportQualityStandard.md) | Report evidence semantics, visual tokens, fixed layout and print acceptance contract |
| [Design/TechnicalArchitecture.md](Design/TechnicalArchitecture.md) | Stable code map, execution lifecycle, run-state model, and extension points |
| [Design/ForwardArchitecturePlan.md](Design/ForwardArchitecturePlan.md) | Target-state boundary plan and longer-term architecture direction |
| [Design/ExtensionIntegrationProposal.md](Design/ExtensionIntegrationProposal.md) | Official-source assessment and gated roadmap for conformance, Apps, Skills, and Tasks integration |
| [Design/V2AssuranceArchitecture.md](Design/V2AssuranceArchitecture.md) | Governing breaking V2 design for claims, independent assessments, certificate eligibility, and provider dependency |
| [Design/V2DependencyStrategy.md](Design/V2DependencyStrategy.md) | V2 package admission, official MCP reuse, cryptography, and supply-chain decisions |
| [Design/Schemas.md](Design/Schemas.md) | Schema registry design, supported versions, and version-management rules |
| [Schemas/](Schemas/) | Versioned JSON Schema contracts for canonical machine artifacts |
| [V2BreakingChanges.md](V2BreakingChanges.md) | Internal migration record for intentionally removed V1 semantics and V2 replacements |
| [Design/EnterpriseRenewalExecutionPlan.md](Design/EnterpriseRenewalExecutionPlan.md) | Active renewal milestones, ownership, scale invariants, and evidence gates |
| [../Mcp.Compliance.Spec/schema/README.md](../Mcp.Compliance.Spec/schema/README.md) | Embedded schema folder layout used by the spec project |

## Contribution And Development

| Document | Purpose |
| --- | --- |
| [ContributorEnvironment.md](ContributorEnvironment.md) | Local setup expectations for contributors |
| [../CONTRIBUTING.md](../CONTRIBUTING.md) | Branching, testing, review, and pull request workflow |
| [../Mcp.Benchmark.CLI/README.md](../Mcp.Benchmark.CLI/README.md) | Responsibilities of the CLI host project |
| [../Mcp.Benchmark.Tests/README.md](../Mcp.Benchmark.Tests/README.md) | Test suite layout, fixtures, and execution guidance |

## Documentation Rules

- Keep docs aligned with current CLI behavior, supported transports, and released artifact formats.
- Prefer durable references over time-bound task tracking or historical delivery notes.
- Generate live validation artifacts under the operating system temporary directory and delete them after review. Commit only synthetic, reviewed snapshots under test fixtures; permanent docs contain secret-free summaries rather than live captures.
- Keep only governing architecture execution plans with measurable evidence gates; remove disposable task notes and stale delivery trackers.

## When Opening An Issue

Include the following so a report can be reproduced quickly:

- The exact command and arguments used
- The MCP endpoint or STDIO command that was tested
- The `mcpval` version or release source
- A sanitized Markdown report, JSON result, or relevant session-log excerpt
