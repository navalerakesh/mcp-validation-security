using AngleSharp.Html.Parser;
using FluentAssertions;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Constants;
using Mcp.Benchmark.Infrastructure.Services.Reporting;
using Mcp.Benchmark.Tests.Fixtures;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;

namespace Mcp.Benchmark.Tests.Unit.Reporting;

public sealed class ValidationHtmlAccessibilityTests
{
    [Theory]
    [InlineData("")]
    [InlineData("fr-FR")]
    public void Projection_ShouldUseArtifactCultureAndRestoreItsCaller(string cultureName)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var callerCulture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            CultureInfo.CurrentCulture = callerCulture;
            CultureInfo.CurrentUICulture = callerCulture;
            var result = ReportSnapshotTestData.CreateComprehensiveResult();
            var projection = new ValidationHtmlReportDocumentFactory().Create(result, result.ValidationConfig.Reporting, false);
            CultureInfo.CurrentCulture.Should().BeSameAs(callerCulture);
            CultureInfo.CurrentUICulture.Should().BeSameAs(callerCulture);
            var html = new ValidationReportRenderer().GenerateHtmlReport(result, result.ValidationConfig.Reporting, false);
            var overview = new HtmlParser().ParseDocument(html).GetElementById("evidence-and-actions")!;

            foreach (var metric in projection.OverviewMetrics)
                overview.TextContent.Should().Contain(metric.Value);
            CultureInfo.CurrentCulture.Should().BeSameAs(callerCulture);
            CultureInfo.CurrentUICulture.Should().BeSameAs(callerCulture);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Disclosures_ShouldSeparateGroupsFromFlatRecordsAndKeepIconsDecorative(bool verbose)
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        var document = new HtmlParser().ParseDocument(
            new ValidationReportRenderer().GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose));

        foreach (var summary in document.QuerySelectorAll("summary"))
        {
            summary.ParentElement!.LocalName.Should().Be("details");
            summary.QuerySelectorAll(":scope > .disclosure-label").Should().ContainSingle()
                .Which.TextContent.Should().NotBeNullOrWhiteSpace();
            var chevron = summary.QuerySelectorAll(":scope > .disclosure-chevron").Should().ContainSingle().Subject;
            chevron.GetAttribute("aria-hidden").Should().Be("true");
            chevron.TextContent.Should().BeEmpty("decoration must not change disclosure labels or printed evidence");
            chevron.HasAttribute("tabindex").Should().BeFalse();
        }
        document.QuerySelectorAll("details[id^='domain-']").Should()
            .OnlyContain(element => element.ClassList.Contains("disclosure-group"));
        document.QuerySelectorAll("article[data-claim-id] details").Should()
            .OnlyContain(element => !element.ClassList.Contains("disclosure-group"),
                "routine claim references are flat supporting records, not major cards");
        document.QuerySelectorAll("#technical-evidence > section > details[open] > summary > h2").Should().NotBeEmpty();
        document.QuerySelectorAll(".report-section").Should().OnlyContain(section => section.HasAttribute("open"));
        if (verbose)
            document.QuerySelectorAll(".domain-disclosure > summary .disclosure-label")
                .Should().Contain(element => element.TextContent.StartsWith("Tool catalog records", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ClaimCounts_ShouldUseOneOutcomeTableWithAnExplicitTotal(bool verbose, bool empty)
    {
        var result = empty ? new ValidationResult() : ReportSnapshotTestData.CreateComprehensiveResult();
        var html = new ValidationReportRenderer().GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose);
        var document = new HtmlParser().ParseDocument(html);
        var table = document.QuerySelectorAll("#claim-outcomes").Should().ContainSingle().Subject;

        document.QuerySelectorAll(".calibration-table").Should().BeEmpty("claim counts are not scores and already have an outcome table");
        table.QuerySelectorAll("thead th").Select(element => element.TextContent).Should().Equal("Outcome", "Count");
        table.QuerySelectorAll("tbody tr").Should().HaveCount(Enum.GetValues<AssuranceClaimOutcome>().Length);
        foreach (var outcome in Enum.GetValues<AssuranceClaimOutcome>())
        {
            var row = table.QuerySelectorAll("tbody tr").Single(element =>
                element.QuerySelector("th")!.TextContent == ReportContextFormatter.FormatClaimOutcome(outcome));
            row.QuerySelector("td")!.TextContent.Should().Be(result.Assurance.Claims.Count(claim => claim.Outcome == outcome).ToString());
        }
        table.QuerySelector("tfoot th")!.TextContent.Should().Be("Total recorded claims");
        table.QuerySelector("tfoot td")!.TextContent.Should().Be(result.Assurance.Claims.Count.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Overview_ShouldPresentEachProjectedMetricOnceAsUnframedFacts(bool verbose)
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        var projection = new ValidationHtmlReportDocumentFactory().Create(result, result.ValidationConfig.Reporting, verbose);
        var html = new ValidationReportRenderer().GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose);
        var document = new HtmlParser().ParseDocument(html);
        var overview = document.QuerySelectorAll("#evidence-and-actions details").Single(section =>
            section.QuerySelector("summary > .disclosure-label")?.TextContent == "Independent assessment facts and measurements");

        document.QuerySelectorAll(".score-strip, .score-pill, .principle-rail, .principle-card").Should().BeEmpty();
        var facts = overview.QuerySelectorAll("dl").Should().ContainSingle().Subject;
        facts.QuerySelectorAll("dt").Select(element => element.TextContent)
            .Should().Equal(projection.OverviewMetrics.Select(metric => metric.Label));
        var descriptions = facts.QuerySelectorAll("dd");
        descriptions.Should().HaveCount(projection.OverviewMetrics.Count);
        for (var index = 0; index < projection.OverviewMetrics.Count; index++)
        {
            var metric = projection.OverviewMetrics[index];
            descriptions[index].TextContent.Should().Contain(metric.Value)
                .And.Contain(metric.SupportingText ?? metric.Eyebrow);
        }
        document.QuerySelectorAll("article[data-claim-id]").Should().HaveCount(result.Assurance.Claims.Count);
        if (verbose)
        {
            var performance = document.QuerySelectorAll("section").Single(section =>
                section.QuerySelector(":scope > details > summary > h2")?.TextContent == "Performance Metrics");
            var performanceFacts = performance.QuerySelector(".assessment-section__content > dl")!;
            var load = result.PerformanceTesting!.LoadTesting;
            performanceFacts.QuerySelectorAll("dt").Select(element => element.TextContent).Should().Equal(
                "Average Latency", "95th-Percentile Latency", "Requests / Second", "Error Rate");
            performance.QuerySelectorAll("dt").Should().HaveCount(4, "observed metrics must not be repeated in a second summary");
            performanceFacts.QuerySelectorAll("dd strong").Select(element => element.TextContent).Should().Equal(
                FormattableString.Invariant($"{load.AverageResponseTimeMs:F1} ms"),
                FormattableString.Invariant($"{load.P95ResponseTimeMs:F1} ms"),
                FormattableString.Invariant($"{load.RequestsPerSecond:F2}"),
                FormattableString.Invariant($"{load.ErrorRate:F2}%"));
            var performanceDescriptions = performanceFacts.QuerySelectorAll("dd");
            performanceDescriptions[0].TextContent.Should().Contain("Observed request mean");
            performanceDescriptions[1].TextContent.Should().Contain("Recorded 95th percentile");
            performanceDescriptions[2].TextContent.Should().Contain("Recorded requests per second");
            performanceDescriptions[3].TextContent.Should().Contain("Observed failure percentage");
            string.Join(" ", performanceDescriptions.Select(description => description.TextContent)).Should().NotContain("Target \u2264");
            performance.TextContent.Should().Contain("No latency or error-rate service target is inferred");
        }
    }

    [Theory]
    [InlineData(AssuranceClaimOutcome.Satisfied, "Satisfied", false)]
    [InlineData(AssuranceClaimOutcome.Satisfied, "Satisfied", true)]
    [InlineData(AssuranceClaimOutcome.Violated, "Violated", false)]
    [InlineData(AssuranceClaimOutcome.Violated, "Violated", true)]
    [InlineData(AssuranceClaimOutcome.Error, "Error", false)]
    [InlineData(AssuranceClaimOutcome.Error, "Error", true)]
    [InlineData(AssuranceClaimOutcome.Incomplete, "Incomplete", false)]
    [InlineData(AssuranceClaimOutcome.Incomplete, "Incomplete", true)]
    [InlineData(AssuranceClaimOutcome.ReviewRequired, "Review required", false)]
    [InlineData(AssuranceClaimOutcome.ReviewRequired, "Review required", true)]
    [InlineData(AssuranceClaimOutcome.NotApplicable, "Not applicable", false)]
    [InlineData(AssuranceClaimOutcome.NotApplicable, "Not applicable", true)]
    public void RecordedClaims_ShouldUseReadableOutcomeLabelsWithoutChangingFilterValues(
        AssuranceClaimOutcome outcome, string label, bool verbose)
    {
        var claim = new AssuranceClaim
        {
            ClaimId = "readable-outcome", Subject = "Synthetic subject", Outcome = outcome,
            Dimension = AssuranceDimension.CoreProtocol, RequirementLevel = AssuranceRequirementLevel.Must,
            Authority = AssuranceAuthority.OfficialSpecification, Source = new AssuranceSourceReference { Revision = "fixture" },
            Summary = "Synthetic recorded assertion."
        };
        var result = new ValidationResult
        {
            Assurance = new AssuranceEvaluation
            {
                Profile = AssuranceProfileCatalog.Inventory, Claims = [claim],
                CertificateEligibility = new CertificateEligibilityAssessment { ProfileId = "inventory", Status = CertificateEligibilityStatus.Ineligible }
            }
        };
        var html = new ValidationReportRenderer().GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose);
        var document = new HtmlParser().ParseDocument(html);
        var article = document.QuerySelector("article[data-claim-id]")!;

        article.GetAttribute("data-claim-outcome").Should().Be(outcome.ToString());
        article.QuerySelectorAll("p").Single(element => element.QuerySelector("strong")?.TextContent == "Outcome:")
            .TextContent.Should().StartWith($"Outcome: {label} ");
        document.QuerySelectorAll("#claim-outcomes tbody th").Select(element => element.TextContent).Should().Contain(label);
        document.QuerySelectorAll("#claim-outcome option").Single(element => element.GetAttribute("value") == outcome.ToString())
            .TextContent.Should().Be(label);
        claim.Outcome.Should().Be(outcome);
    }

    [Fact]
    public void LargeReport_ShouldRetainExactClaimAndToolInventories()
    {
        var result = ReportSnapshotTestData.CreateLargeReportResult().CloneWithoutSecrets();
        result.Assurance.Claims.Should().HaveCount(10_000);
        result.Assurance.Claims.Select(claim => claim.ClaimId).Should().OnlyHaveUniqueItems();
        result.ToolValidation!.ToolsDiscovered.Should().Be(1000);
        result.ToolValidation.ToolResults.Should().HaveCount(1000);
        result.ToolValidation.ToolResults.Select(tool => tool.ToolName).Should().OnlyHaveUniqueItems();
        result.ToolValidation.ToolResults.Skip(2).Should().OnlyContain(tool => tool.Status == TestStatus.Skipped);
        var html = new ValidationReportRenderer().GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose: true);
        var document = new HtmlParser().ParseDocument(html);
        document.QuerySelectorAll("article[data-claim-id]").Should().HaveCount(10_000);
        document.QuerySelectorAll("article[data-claim-id][hidden]").Should().BeEmpty();
        var text = document.Body!.TextContent;
        foreach (var tool in result.ToolValidation.ToolResults)
            text.Should().Contain(tool.ToolName);

        var output = Environment.GetEnvironmentVariable("MCPVAL_REPORT_SCALE_OUTPUT");
        if (!string.IsNullOrWhiteSpace(output))
        {
            Directory.Exists(output).Should().BeFalse("scale evidence must not overwrite an earlier run");
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "report.html"), html);
            File.WriteAllText(Path.Combine(output, "result.json"), System.Text.Json.JsonSerializer.Serialize(
                result.CloneWithoutSecrets(), Mcp.Benchmark.CLI.Utilities.ArtifactJsonOptions.Create()));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncompleteClaimSummary_ShouldAgreeWithAllCanonicalIncompleteClaims(bool verbose)
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        var expected = result.Assurance.Claims.Where(claim => claim.Outcome == AssuranceClaimOutcome.Incomplete)
            .Select(claim => claim.ClaimId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        expected.Should().NotBeEmpty("the fixture includes a canonical incomplete claim outside the narrowed assessment lists");
        var html = new ValidationReportRenderer().GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose);
        var document = new HtmlParser().ParseDocument(html);

        document.QuerySelectorAll("#recorded-claims article[data-claim-outcome='Incomplete']")
            .Select(element => element.GetAttribute("data-claim-id")).Should().Equal(expected);
    }

    [Theory]
    [InlineData(false, "\n")]
    [InlineData(true, "\n")]
    [InlineData(false, "\r\n")]
    [InlineData(true, "\r")]
    public void ReportPolicy_ShouldAllowOnlyExactStylesheetAndFixedLocalScript(bool verbose, string lineEnding)
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        var html = new ValidationReportRenderer().GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose);
        var document = new HtmlParser().ParseDocument(html.ReplaceLineEndings(lineEnding));
        var stylesheet = document.QuerySelectorAll("style").Should().ContainSingle().Subject.TextContent;
        var expectedHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(stylesheet)));
        var script = document.QuerySelectorAll("script").Should().ContainSingle().Subject.TextContent;
        var expectedScriptHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script)));
        var policy = document.QuerySelector("meta[http-equiv='Content-Security-Policy']")!.GetAttribute("content");

        policy.Should().Contain($"style-src 'sha256-{expectedHash}'");
        policy.Should().Contain("default-src 'none'");
        policy.Should().Contain($"script-src 'sha256-{expectedScriptHash}'");
        policy.Should().Contain("base-uri 'none'");
        policy.Should().Contain("form-action 'none'");
        policy.Should().NotContain("unsafe-inline");
        document.QuerySelectorAll("[style],iframe,object,form").Should().BeEmpty();
        document.GetElementById("claim-filters")!.HasAttribute("hidden").Should().BeTrue();
        document.QuerySelectorAll("article[data-claim-id][hidden]").Should().BeEmpty();
        script.Should().NotContain("innerHTML").And.NotContain("fetch(").And.NotContain("eval(");
    }

    [Theory]
    [InlineData(false, ValidationStatus.Passed, "1")]
    [InlineData(true, ValidationStatus.Passed, "1")]
    [InlineData(false, ValidationStatus.Cancelled, "124")]
    public void ReportOpening_ShouldRetainPolicyFailureExitAndExactErrorCounts(bool verbose, ValidationStatus status, string exit)
    {
        var outcomes = new[] { AssuranceClaimOutcome.Satisfied, AssuranceClaimOutcome.Violated }
            .Concat(Enumerable.Repeat(AssuranceClaimOutcome.Error, 9));
        var result = new ValidationResult
        {
            OverallStatus = status,
            PolicyOutcome = new ValidationPolicyOutcome { Passed = false, Summary = "Synthetic deployment policy rejected this scope." },
            Assurance = new AssuranceEvaluation
            {
                Profile = AssuranceProfileCatalog.Ci,
                CertificateEligibility = new CertificateEligibilityAssessment
                {
                    ProfileId = "ci", Status = CertificateEligibilityStatus.Ineligible
                },
                Assessments = new AssuranceAssessmentSet
                {
                    CoreConformance = new CoreConformanceAssessment { Status = CoreConformanceStatus.Conformant },
                    SecurityAssurance = new SecurityAssuranceAssessment { Status = SecurityAssuranceStatus.Verified },
                    OperationalReadiness = new OperationalReadinessAssessment { Status = OperationalReadinessStatus.Ready }
                },
                Claims = outcomes.Select((outcome, index) => new AssuranceClaim
                {
                    ClaimId = $"claim-{index}", Subject = $"subject-{index}", Outcome = outcome,
                    Dimension = AssuranceDimension.ExecutionIntegrity, RequirementLevel = AssuranceRequirementLevel.Policy,
                    Authority = AssuranceAuthority.ProviderPolicy, Source = new AssuranceSourceReference { Revision = "test" },
                    Summary = $"Recorded {outcome} for subject {index}."
                }).ToArray()
            }
        };
        var html = new ValidationReportRenderer().GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose);
        var document = new HtmlParser().ParseDocument(html);
        var facts = document.QuerySelectorAll("#assessment-decision .assessment-facts > div");

        facts.Single(row => row.QuerySelector("dt")!.TextContent == "Policy disposition").QuerySelector("dd")!.TextContent.Should().Be("Failed");
        facts.Single(row => row.QuerySelector("dt")!.TextContent == "Recommended exit").QuerySelector("dd")!.TextContent.Should().Be(exit);
        document.GetElementById("assessment-decision")!.TextContent.Should().Contain(result.PolicyOutcome.Summary);
        var counts = document.QuerySelectorAll("#claim-outcomes tbody tr");
        counts.Single(row => row.QuerySelector("th")!.TextContent == "Error").QuerySelector("td")!.TextContent.Should().Be("9");
        counts.Single(row => row.QuerySelector("th")!.TextContent == "Violated").QuerySelector("td")!.TextContent.Should().Be("1");
        counts.Single(row => row.QuerySelector("th")!.TextContent == "Incomplete").QuerySelector("td")!.TextContent.Should().Be("0");
        document.GetElementById("claim-outcomes")!.Closest("details")!.QuerySelector("summary")!.TextContent.Should().Contain("Outcome counts");
        var claims = document.QuerySelectorAll("article[data-claim-id]");
        claims.Should().HaveCount(result.Assurance.Claims.Count);
        foreach (var claim in result.Assurance.Claims)
        {
            var entry = claims.Single(element => element.GetAttribute("data-claim-id") == claim.ClaimId);
            entry.Id.Should().NotBeNullOrWhiteSpace();
            entry.Closest("details")!.ClassList.Should().Contain("claims-disclosure");
            entry.HasAttribute("hidden").Should().BeFalse("native disclosure must not remove canonical records");
            entry.TextContent.Should().Contain(claim.Summary);
            entry.TextContent.Should().Contain(claim.Outcome.ToString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReportOpening_ShouldBeStaticDocumentWithDecisionAndActionsBeforeTechnicalEvidence(bool verbose)
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        var html = new ValidationReportRenderer().GenerateHtmlReport(result, result.ValidationConfig.Reporting, verbose);
        var document = new HtmlParser().ParseDocument(html);

        document.QuerySelectorAll("main").Should().ContainSingle();
        document.QuerySelector("h1")!.TextContent.Should().Be(new Uri(result.ServerConfig.Endpoint!).Host);
        document.QuerySelector(".report-kind")!.TextContent.Should().Be("Server assessment");
        foreach (var id in new[] { "assessment-decision", "evidence-and-actions" })
        {
            var section = document.GetElementById(id);
            section.Should().NotBeNull();
            section!.Closest("details").Should().BeNull("decision-critical content must not require disclosure");
            section.QuerySelectorAll(".panel,.brief-grid,.status-panel").Should().BeEmpty();
        }
        html.IndexOf("id=\"evidence-and-actions\"", StringComparison.Ordinal).Should()
            .BeLessThan(html.IndexOf("id=\"technical-evidence\"", StringComparison.Ordinal));
        document.QuerySelector("nav[aria-label='Contents']").Should().NotBeNull();
        foreach (var link in document.QuerySelectorAll("nav[aria-label='Contents'] a"))
            document.GetElementById(link.GetAttribute("href")![1..]).Should().NotBeNull();
        document.QuerySelector(".target-endpoint")!.TextContent.Should().Be(result.ServerConfig.Endpoint);
        document.Body!.TextContent.Should().Contain("Configured scope");
        document.Body.TextContent.Should().NotContain("Tested scope");
    }

    [Fact]
    public void FullReport_ShouldProvideStructuralAccessibilityAndSafeInteractions()
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        var html = new ValidationReportRenderer().GenerateHtmlReport(
            result,
            result.ValidationConfig.Reporting,
            verbose: true);
        var document = new HtmlParser().ParseDocument(html);

        document.DocumentElement!.GetAttribute("lang").Should().Be("en");
        document.QuerySelectorAll("h1").Should().ContainSingle();
        var ids = document.QuerySelectorAll("[id]").Select(element => element.Id).ToArray();
        ids.Should().OnlyHaveUniqueItems();

        foreach (var element in document.QuerySelectorAll("[aria-labelledby]"))
        {
            foreach (var id in element.GetAttribute("aria-labelledby")!.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                document.GetElementById(id).Should().NotBeNull($"aria-labelledby must reference existing id '{id}'");
            }
        }

        document.QuerySelectorAll("article[hidden]").Should().BeEmpty("all claim content must exist in the static document");
        document.QuerySelectorAll("details").Should().OnlyContain(element => element.QuerySelector("summary") != null);
        document.QuerySelectorAll("table").Should().NotBeEmpty();
        document.QuerySelectorAll("table").Should().OnlyContain(table => table.QuerySelectorAll("th").Length > 0);
        document.QuerySelectorAll("a[href]").All(link =>
        {
            var href = link.GetAttribute("href")!;
            if (href.StartsWith('#')) return document.GetElementById(href[1..]) != null;
            if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)) return false;
            return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        }).Should().BeTrue();
        document.QuerySelectorAll("script").Should().ContainSingle();
        document.QuerySelectorAll("[tabindex^='-']").Should().ContainSingle().Which.Id
            .Should().Be("assessment-decision", "the skip destination needs focus without adding a sequential tab stop");
        document.QuerySelectorAll(".producer-signature__divider")
            .Should().OnlyContain(element => element.GetAttribute("aria-hidden") == "true");
        html.Should().Contain("@media print");
        html.ToLowerInvariant().Should().NotContain("onclick=");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThemeTextTokens_ShouldMeetWcagAaContrast(bool dark)
    {
        var result = ReportSnapshotTestData.CreateComprehensiveResult();
        var html = new ValidationReportRenderer().GenerateHtmlReport(
            result,
            result.ValidationConfig.Reporting,
            verbose: true);

        foreach (var (foreground, background) in new[]
        {
            ("text", "surface"), ("muted", "canvas"), ("link", "surface"),
            ("text", "decision-bg"), ("muted", "decision-bg"), ("link", "decision-bg"),
            ("text", "neutral-bg"), ("muted", "surface"),
            ("success", "success-bg"), ("warning", "warning-bg"),
            ("danger", "danger-bg"), ("neutral", "neutral-bg"), ("error", "error-bg")
        })
            Contrast(GetCssColor(html, foreground, dark), GetCssColor(html, background, dark)).Should().BeGreaterThanOrEqualTo(4.5);
        Contrast(GetCssColor(html, "control", dark), GetCssColor(html, "surface", dark)).Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public void HostileTargetText_ShouldRemainTextAndNeverCreateActiveElements()
    {
        var result = new ValidationResult
        {
            ServerConfig = new McpServerConfig
            {
                Endpoint = "https://example.test/<script>alert(1)</script>",
                Transport = "http"
            }
        };
        result.Assurance = new AssuranceEvaluation
        {
            Profile = Mcp.Benchmark.Core.Constants.AssuranceProfileCatalog.Inventory,
            Claims =
            [
                new AssuranceClaim
                {
                    ClaimId = "hostile",
                    Subject = "<img src=x onerror=alert(1)>",
                    Dimension = AssuranceDimension.Security,
                    RequirementLevel = AssuranceRequirementLevel.SecurityControl,
                    Authority = AssuranceAuthority.Heuristic,
                    Source = new AssuranceSourceReference { Uri = "javascript:alert(1)", Revision = "test" },
                    Outcome = AssuranceClaimOutcome.ReviewRequired,
                    Summary = "<script>alert(2)</script>"
                }
            ],
            CertificateEligibility = new CertificateEligibilityAssessment
            {
                ProfileId = "inventory",
                Status = CertificateEligibilityStatus.Ineligible
            }
        };
        var html = new ValidationReportRenderer().GenerateHtmlReport(result, new ReportingConfig(), verbose: true);
        var document = new HtmlParser().ParseDocument(html);

        document.QuerySelectorAll("img").Should().BeEmpty();
        document.QuerySelectorAll("script").Should().ContainSingle().Subject.TextContent.Should().NotContain("alert(");
        document.QuerySelectorAll("a[href^='javascript:'],a[href^='data:']").Should().BeEmpty();
        document.Body!.TextContent.Should().Contain("<script>alert(2)</script>");
    }

    private static (int Red, int Green, int Blue) GetCssColor(string html, string name, bool dark)
    {
        var match = Regex.Match(html, $@"--{Regex.Escape(name)}:\s*light-dark\(#(?<light>[0-9a-fA-F]{{6}}),\s*#(?<dark>[0-9a-fA-F]{{6}})\)");
        match.Success.Should().BeTrue($"CSS variable --{name} must be present");
        var hex = match.Groups[dark ? "dark" : "light"].Value;
        return (
            Convert.ToInt32(hex[..2], 16),
            Convert.ToInt32(hex[2..4], 16),
            Convert.ToInt32(hex[4..], 16));
    }

    private static double Contrast(
        (int Red, int Green, int Blue) foreground,
        (int Red, int Green, int Blue) background)
    {
        var foregroundLuminance = Luminance(foreground);
        var backgroundLuminance = Luminance(background);
        return (Math.Max(foregroundLuminance, backgroundLuminance) + 0.05) /
            (Math.Min(foregroundLuminance, backgroundLuminance) + 0.05);
    }

    private static double Luminance((int Red, int Green, int Blue) color) =>
        0.2126 * Linearize(color.Red) +
        0.7152 * Linearize(color.Green) +
        0.0722 * Linearize(color.Blue);

    private static double Linearize(int channel)
    {
        var value = channel / 255d;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
}
