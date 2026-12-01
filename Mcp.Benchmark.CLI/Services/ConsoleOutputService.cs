using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using Mcp.Benchmark.CLI.Services.Formatters;
using Mcp.Benchmark.CLI.Utilities;
using Mcp.Benchmark.Core.Abstractions;
using Mcp.Benchmark.Core.Models;

namespace Mcp.Benchmark.CLI.Services;

/// <summary>
/// Professional console output service for displaying validation results with appropriate formatting.
/// Provides clean, readable output with strategic emoji usage for enhanced user experience.
/// </summary>
public class ConsoleOutputService : IConsoleOutputService
{
    private readonly bool _useColors;
    private readonly CliSessionContext _sessionContext;
    private bool _verbose;
    private bool _structured;
    private bool _sessionBannerDisplayed;

    public ConsoleOutputService(CliSessionContext sessionContext)
    {
        _sessionContext = sessionContext ?? throw new ArgumentNullException(nameof(sessionContext));
        _useColors = !Console.IsOutputRedirected;
        _verbose = false;
    }

    public void SetVerbose(bool verbose)
    {
        _verbose = verbose;
    }

    public void SetStructuredOutput(bool structured)
    {
        _structured = structured;
    }

    /// <summary>
    /// Displays the main validation results in a professional, clean format.
    /// </summary>
    public void DisplayValidationResults(ValidationResult result, bool showDetails = false)
    {
        if (_structured) return;
        ValidationFormatter.DisplayResults(result, showDetails, _useColors, _verbose);
    }

    public void WriteError(string message)
    {
        if (_structured) return;
        FormatterUtils.WriteLineWithColor($"❌ Error: {message}", ConsoleColor.Red, _useColors);
    }

    public void WriteWarning(string message)
    {
        if (_structured) return;
        FormatterUtils.WriteLineWithColor($"⚠️ Warning: {message}", ConsoleColor.Yellow, _useColors);
    }

    public void WriteInfo(string message)
    {
        if (_structured) return;
        if (_verbose)
        {
            FormatterUtils.WriteLineWithColor($"ℹ️ {message}", ConsoleColor.White, _useColors);
        }
    }

    public void WriteSuccess(string message)
    {
        if (_structured) return;
        FormatterUtils.WriteLineWithColor($"✅ {message}", ConsoleColor.Green, _useColors);
    }

    public void DisplayValidationPlan(string title, McpServerConfig serverConfig)
    {
        if (_structured) return;
        DisplaySessionBanner();
        Console.WriteLine();
        WriteHeader(title.ToUpperInvariant());

        WriteInfo($"Server: {serverConfig?.Endpoint ?? "unknown"}");
        WriteInfo($"Transport: {serverConfig?.Transport ?? "unknown"}");
        WriteInfo($"Timeout: {serverConfig?.TimeoutMs ?? 0}ms");

        if (!string.IsNullOrEmpty(serverConfig?.Authentication?.Token))
        {
            WriteInfo("Authentication: configured");
        }

        Console.WriteLine();
        ShowProgress("Initializing validation...", false);
    }

    public void ShowProgress(string message, bool showSpinner = true)
    {
        if (_structured) return;
        if (showSpinner)
        {
            Console.Write($"{message} ");
            FormatterUtils.WriteWithColor("⏳", ConsoleColor.Yellow, _useColors);
            Console.WriteLine();
        }
        else
        {
            WriteInfo(message);
        }
    }

    public void DisplayHealthCheckResults(HealthCheckResult result, TimeSpan totalTime, bool verbose = false)
    {
        if (_structured) return;
        Console.WriteLine();

        var statusLabel = GetHealthStatusLabel(result);

        if (result.IsHealthy)
        {
            WriteSuccess("Server is healthy");
        }
        else if (result.Disposition == HealthCheckDisposition.Protected)
        {
            WriteWarning("Server is reachable but protected");
        }
        else if (result.Disposition == HealthCheckDisposition.TransientFailure)
        {
            WriteWarning("Health check encountered transient capacity or transport constraints");
        }
        else if (result.Disposition == HealthCheckDisposition.Inconclusive)
        {
            WriteWarning("Server responded, but the health handshake was inconclusive");
        }
        else
        {
            WriteError("Server is unhealthy");
        }

        Console.WriteLine();
        WriteHeader("Health Check Results");
        WriteInfo($"Status: {statusLabel}");
        WriteInfo($"Response Time: {result.ResponseTimeMs:F1}ms");
        WriteInfo($"Total Check Time: {totalTime.TotalMilliseconds:F1}ms");

        if (!string.IsNullOrEmpty(result.ServerVersion))
        {
            WriteInfo($"Server Version: {result.ServerVersion}");
        }

        var observedProtocol = string.IsNullOrWhiteSpace(result.ProtocolVersion) ? "not recorded" : result.ProtocolVersion;
        Console.WriteLine($"Observed Protocol Version: {System.Text.Json.JsonEncodedText.Encode(observedProtocol)}");

        var handshake = result.InitializationDetails;
        var handshakePayload = handshake?.Payload;
        if (!string.IsNullOrWhiteSpace(handshakePayload?.ServerInfo?.Name))
        {
            var versionSuffix = string.IsNullOrWhiteSpace(handshakePayload.ServerInfo?.Version)
                ? string.Empty
                : $" v{handshakePayload.ServerInfo!.Version}";
            WriteInfo($"Implementation: {handshakePayload.ServerInfo!.Name}{versionSuffix}");
        }

        if (handshake != null)
        {
            var handshakeDuration = handshake.Transport.Duration.TotalMilliseconds;
            if (handshakeDuration > 0)
            {
                WriteInfo($"Handshake Duration: {handshakeDuration:F1}ms");
            }

            if (handshake.Transport.StatusCode.HasValue)
            {
                WriteInfo($"Handshake HTTP Status: {handshake.Transport.StatusCode}");
            }

            if (verbose && handshakePayload?.Capabilities != null)
            {
                var capabilityFlags = new List<string>();
                if (handshakePayload.Capabilities.Tools != null) capabilityFlags.Add("tools");
                if (handshakePayload.Capabilities.Resources != null) capabilityFlags.Add("resources");
                if (handshakePayload.Capabilities.Prompts != null) capabilityFlags.Add("prompts");
                if (CapabilityDisplayPolicy.HasLegacyLogging(handshakePayload.Capabilities)) capabilityFlags.Add(CapabilityDisplayPolicy.LegacyLoggingLabel);
                if (handshakePayload.Capabilities.Completions != null) capabilityFlags.Add("completions");
                if (capabilityFlags.Count > 0)
                {
                    WriteInfo($"Declared Capabilities: {string.Join(", ", capabilityFlags)}");
                }
            }
        }

        if (!string.IsNullOrEmpty(result.ErrorMessage))
        {
            WriteError($"Error: {result.ErrorMessage}");
        }

        if (verbose && result.ServerMetadata?.Count > 0)
        {
            Console.WriteLine();
            WriteHeader("Server Metadata");
            foreach (var metadata in result.ServerMetadata)
            {
                WriteInfo($"{metadata.Key}: {metadata.Value}");
            }
        }

        Console.WriteLine();
    }

    private static string GetHealthStatusLabel(HealthCheckResult result)
    {
        return result.Disposition switch
        {
            HealthCheckDisposition.Healthy => "Healthy",
            HealthCheckDisposition.Protected => "Reachable (Protected)",
            HealthCheckDisposition.TransientFailure => "Transient Failure",
            HealthCheckDisposition.Inconclusive => "Inconclusive",
            HealthCheckDisposition.Unhealthy => "Unhealthy",
            _ => result.IsHealthy ? "Healthy" : "Unhealthy"
        };
    }

    public void WriteHeader(string title, ConsoleColor color = ConsoleColor.Cyan)
    {
        if (_structured) return;
        FormatterUtils.WriteLineWithColor(title, color, _useColors);
    }

    public void DisplayConfigurationStatus(string? configPath, bool loaded)
    {
        if (_structured) return;
        if (configPath != null)
        {
            if (loaded)
            {
                WriteSuccess($"Configuration loaded from: {configPath}");
                WriteInfo("Configuration successfully applied");
            }
            else
            {
                WriteError($"Invalid configuration file: {configPath}");
            }
        }
        else
        {
            WriteInfo("Using default configuration");
        }
    }

    public void DisplayDiscoveryPlan(McpServerConfig serverConfig, string format)
    {
        if (_structured) return;
        DisplaySessionBanner();
        DiscoveryFormatter.DisplayPlan(serverConfig, format,
            (text, color) => FormatterUtils.WriteLineWithColor(text, color, _useColors),
            WriteInfo);
    }

    public void DisplayServerCapabilities(ServerCapabilities capabilities, string format, bool verbose)
    {
        if (_structured) return;
        CapabilityFormatter.Display(capabilities, format, verbose,
            (text, color) => FormatterUtils.WriteWithColor(text, color, _useColors));
    }

    public void DisplayReportPlan(FileInfo inputFile, string outputPath, string format, ValidationResult validationResult)
    {
        if (_structured) return;
        DisplaySessionBanner();
        Console.WriteLine();
        WriteHeader("REPORT GENERATION");

        WriteInfo($"Input File: {inputFile.Name}");
        WriteInfo($"Output File: {Path.GetFileName(outputPath)}");
        WriteInfo($"Format: {format.ToUpper()}");
        WriteInfo($"Validation ID: {validationResult.ValidationId}");
        WriteInfo($"Server: {validationResult.ServerConfig.Endpoint}");
        WriteInfo(validationResult.Assurance.Profile.CertificateEligible
            ? $"Certificate Eligibility: {validationResult.Assurance.CertificateEligibility.Status}"
            : "Certificate Outcome: this profile does not issue certificates.");
        if (validationResult.Assurance.Assessments.NativeAssessment is { } native)
            WriteInfo($"Native Assessment: {native.Status} ({native.Revision}); selected-scope diagnostics, not official conformance.");
        WriteInfo($"Core Conformance: {validationResult.Assurance.Assessments.CoreConformance.Status}");
        WriteInfo($"Security Assurance: {validationResult.Assurance.Assessments.SecurityAssurance.Status}");
        WriteInfo($"Operational Readiness: {validationResult.Assurance.Assessments.OperationalReadiness.Status}");
        WriteInfo($"Evidence: {validationResult.Assurance.EvidenceSummary.EvidenceCoverageRatio:P1} coverage / {validationResult.Assurance.EvidenceSummary.EvidenceConfidenceRatio:P1} confidence");
        Console.WriteLine();
        Console.Write("Generating report... ");
    }

    public void DisplaySessionBanner()
    {
        if (_structured) return;
        if (_sessionBannerDisplayed)
        {
            return;
        }

        _sessionBannerDisplayed = true;

        Console.WriteLine();
        WriteHeader("SESSION", ConsoleColor.Magenta);
        FormatterUtils.WriteLineWithColor($"Session ID: {_sessionContext.SessionId}", ConsoleColor.White, _useColors);

        var persistenceLabel = _sessionContext.PersistenceMode switch
        {
            PersistenceMode.Session => "session",
            PersistenceMode.ExplicitOutput => "explicit-output",
            _ => "ephemeral"
        };

        FormatterUtils.WriteLineWithColor($"Persistence: {persistenceLabel}", ConsoleColor.White, _useColors);

        if (_sessionContext.CanPersistSessionArtifacts)
        {
            FormatterUtils.WriteLineWithColor($"State Path: {_sessionContext.StateDirectory}", ConsoleColor.White, _useColors);
        }

        if (_sessionContext.CanPersistLogs)
        {
            FormatterUtils.WriteLineWithColor($"Log File: {_sessionContext.LogFilePath}", ConsoleColor.White, _useColors);
        }

        Console.WriteLine();
    }

    public void WriteSessionLogHint(string? context = null)
    {
        if (_structured) return;
        if (!_sessionContext.CanPersistLogs)
        {
            return;
        }

        var prefix = string.IsNullOrWhiteSpace(context) ? string.Empty : context.EndsWith(':') ? context + ' ' : context + ": ";
        FormatterUtils.WriteLineWithColor(
            $"{prefix}See session log for details: {_sessionContext.LogFilePath}",
            ConsoleColor.DarkGray,
            _useColors);
    }
}
