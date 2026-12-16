using System.Globalization;
using System.Text;
using System.Text.Json;
using StrataLint.Cli;
using StrataLint.Engine;
using Xunit.Sdk;

namespace StrataLint.CliIntegration.Tests;

[Collection(AdmissionStandardErrorConsoleCollection.Name)]
public sealed class AdmissionStandardErrorTests
{
    private const string FixturePath = "Library/notes/Fixture.md";
    private const string TimingEvent = """
        {"event":"gate_stage_timing","level":"information","scope":"admission-check","stage":"repository-read","status":"passed","elapsed_seconds":1}
        """;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ScopedChecksAcceptTimingOnStandardError(bool delta, bool emitTiming)
    {
        using var temporary = new TemporaryDirectory();
        var (environment, arguments) = CreateScopedCheck(temporary.Path, "fixture\n", delta, emitTiming);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var originalOutput = Console.Out;
        var originalError = Console.Error;
        int exitCode;
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            exitCode = CliApplication.Run(arguments, environment, new SystemCliConsole());
        }
        finally
        {
            Console.SetOut(originalOutput);
            Console.SetError(originalError);
        }

        Assert.True(exitCode == 0, output.ToString() + error);
        using var verdict = JsonDocument.Parse(output.ToString());
        var executed = verdict.RootElement.GetProperty("executed").EnumerateArray()
            .Select(static value => value.GetString()).ToArray();
        Assert.NotEmpty(executed);
        if (delta) Assert.Contains("SL-003", executed);
        var standardError = Encoding.UTF8.GetBytes(error.ToString());
        if (emitTiming)
        {
            var line = Assert.Single(error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
            using var timing = JsonDocument.Parse(line);
            Assert.Equal("gate_stage_timing", timing.RootElement.GetProperty("event").GetString());
            Assert.Equal("repository-read", timing.RootElement.GetProperty("stage").GetString());
            Assert.Equal(1, timing.RootElement.GetProperty("elapsed_seconds").GetDouble());
        }
        else
        {
            Assert.Empty(standardError);
        }

        AdmissionStandardError.AssertOnlyTimingEvents(standardError);
        Assert.ThrowsAny<XunitException>(() => AdmissionStandardError.AssertOnlyTimingEvents(
            Encoding.UTF8.GetBytes(error.ToString() + "unexpected stderr\n")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedScopedChecksPrintBlockingFindingOnceOnStandardError(bool delta)
    {
        using var temporary = new TemporaryDirectory();
        const string invalidAnchor = """
            /- GID: D5/B/S0/Carrier/AnchorProbe
               generality: G
               mirror-B: none(waiver:test-fixture)
               mirror-E: none(waiver:test-fixture)
               anchors: [D5/S0/Carrier/Ring]
               digest: Fixture. -/
            """ + "\n";
        var content = delta ? new string('\n', 3001) : invalidAnchor;
        var rule = delta ? "SL-003" : "SL-015";
        var message = delta
            ? "library document spans 3001 lines (hard limit 3000); split material into separate notes and link related notes"
            : "anchor 'D5/S0/Carrier/Ring' is not a canonical external anchor";
        var (environment, arguments) = CreateScopedCheck(temporary.Path, content, delta, emitTiming: false);
        var console = new BufferedConsole();

        var exitCode = CliApplication.Run(arguments, environment, console);

        Assert.True(exitCode == 1, console.Output + console.Error);
        using var verdict = JsonDocument.Parse(console.Output);
        var finding = Assert.Single(verdict.RootElement.GetProperty("diagnostics").EnumerateArray(), diagnostic =>
            diagnostic.GetProperty("AdmissionEffect").GetInt32() == (int)AdmissionEffect.Block);
        Assert.Equal(rule, finding.GetProperty("RuleId").GetProperty("Value").GetString());
        Assert.Equal(FixturePath, finding.GetProperty("Path").GetString());
        Assert.Equal(message, finding.GetProperty("Message").GetString());
        Assert.Equal($"{rule} {FixturePath}: {message}\n", console.Error);
    }

    [Theory]
    [InlineData("passed")]
    [InlineData("failed")]
    public void TimingPhaseStatusIsInformationalAndMultipleEventsAreAccepted(string status)
    {
        var line = TimingEvent.Replace("passed", status, StringComparison.Ordinal);
        AdmissionStandardError.AssertOnlyTimingEvents(Encoding.UTF8.GetBytes(line + "\r\n" + line + "\n"));
    }

    public static TheoryData<string> UnexpectedStandardError => new()
    {
        "unexpected stderr\n",
        "gate_stage_timing\n",
        "{\n",
        "null\n",
        "[]\n",
        "\n",
        TimingEvent + "\nunexpected stderr\n",
        "unexpected stderr\n" + TimingEvent,
        TimingEvent.Replace("gate_stage_timing", "other_event", StringComparison.Ordinal),
        TimingEvent.Replace("information", "warning", StringComparison.Ordinal),
        TimingEvent.Replace("admission-check", "other-scope", StringComparison.Ordinal),
        TimingEvent.Replace("repository-read", "", StringComparison.Ordinal),
        TimingEvent.Replace("passed", "unknown", StringComparison.Ordinal),
        TimingEvent.Replace(":1}", ":-1}", StringComparison.Ordinal),
        TimingEvent.Replace(":1}", ":0.5}", StringComparison.Ordinal),
        TimingEvent.Replace(":1}", ":1e999}", StringComparison.Ordinal),
        TimingEvent.Replace(":1}", ":\"1\"}", StringComparison.Ordinal),
        TimingEvent.Replace(":1}", ":1,\"message\":\"warning\"}", StringComparison.Ordinal),
        TimingEvent.Replace("\"elapsed_seconds\":1", "\"message\":\"warning\"", StringComparison.Ordinal),
        TimingEvent.Replace("\"level\":\"information\"", "\"level\":null", StringComparison.Ordinal),
    };

    [Theory]
    [MemberData(nameof(UnexpectedStandardError))]
    public void NonTimingStandardErrorStillFails(string error) =>
        Assert.ThrowsAny<XunitException>(() => AdmissionStandardError.AssertOnlyTimingEvents(Encoding.UTF8.GetBytes(error)));

    private static (ProductionCliEnvironment Environment, string[] Arguments) CreateScopedCheck(
        string root, string content, bool delta, bool emitTiming)
    {
        var fixture = new RuleFixture();
        fixture.Files[FixturePath] = content;
        fixture.Files["Meta/ReportProducers/scribe-content.json"] = """
            {"schema":"report-producer-scope-v2","registration":"lean-report-inputs.json",
             "scope":"scribe-content","projects":[]}
            """;
        fixture.Files["lean-report-inputs.json"] = """
            {"inspector_sources":{"include":[],"exclude":[]},"producer_scopes":{
             "lean-report":{"include":[],"exclude":[]},"scribe-content":{"include":[],"exclude":[]}}}
            """;
        static RawRepositorySnapshot Snapshot(Dictionary<string, string> files) =>
            RawRepositorySnapshot.Create(files.Select(static pair => RawRepositoryEntry.FromText(pair.Key, pair.Value)));
        var changedPaths = Path.Combine(root, "paths");
        File.WriteAllText(changedPaths, FixturePath + "\0");
        var gateway = new FakeRepositoryGateway(
            RawChangeSet.CreateWithKinds([(FixturePath, RawChangeKind.Added)]), Snapshot(fixture.Files), Snapshot(fixture.Baseline));
        var environment = new ProductionCliEnvironment(root, gateway, new FakeLeanReportSource(null),
            scribeEmissionVerifier: null, new FirstPhaseTimeProvider(emitTiming));
        string[] arguments = delta
            ? ["check-delta", "--protected-base", new string('a', 40), "--changed-paths-from", changedPaths]
            : ["check-current", "--changed-paths-from", changedPaths];
        return (environment, arguments);
    }

    private sealed class FirstPhaseTimeProvider(bool emitTiming) : TimeProvider
    {
        private bool started;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            if (!started)
            {
                started = true;
                return 0;
            }

            return emitTiming ? AdmissionCheckTiming.ReportingThreshold.Ticks : 0;
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AdmissionStandardErrorConsoleCollection
{
    public const string Name = "Admission standard error console";
}
