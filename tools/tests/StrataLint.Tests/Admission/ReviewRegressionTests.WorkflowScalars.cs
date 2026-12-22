using System.Text.Json;
using StrataLint.Engine;

namespace StrataLint.Tests;

public sealed partial class ReviewRegressionTests
{
    [Fact]
    public void Sl019EmbeddedVisitsAdjacentUtf8ContainersBeforeTheUnescapedSuffix()
    {
        var payload = " \uFEFF中😀{\"z\":0,\"a\":{\"fail\uFEFFure\":true}}"
            + "[{\"type\":\"exception\"}]{\"b\":{\"failure\":true}}\\u0066ailure ";
        Assert.Equal<string>([
            "unledgered anomaly at $.payload.a",
            "unknown anomaly-bearing schema at $.payload[0]",
            "unledgered anomaly at $.payload.b",
            "unknown anomaly-bearing schema at $.payload",
        ], EmbeddedMessages(payload));
    }

    [Fact]
    public void Sl019EmbeddedWorkflowProbeKeepsScanningAndResetsTheNestedAddress()
    {
        const string path = ".github/workflows/diagnostics.yml";
        var fixture = new RuleFixture();
        fixture.Files[path] = """
            jobs:
              verify:
                steps:
                  - name: 'failure() {"case":{"msg":"failure()"}[{"failure":true}]'
                  - if: 'failure() "\u006bind":broken'
            """ + "\n";
        var result = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(19), fixture.Build().CurrentFacts);
        Assert.Equal<string>([
            "unknown anomaly-bearing schema at $.jobs.verify.steps[0].name.msg",
            "unledgered anomaly at $.jobs.verify.steps[0].name[0]",
            "unknown anomaly-bearing schema at $.jobs.verify.steps[0].name",
            "unknown anomaly-bearing schema at $.jobs.verify.steps[1].if",
        ], result.Diagnostics.Where(d => d.Path == path).Select(d => d.Message));
    }

    [Theory]
    [InlineData("fail{\"key\":\"中\"}ure")]
    [InlineData("\\u00[1]66ailure")]
    [InlineData("exten\uFEFFsion")]
    public void Sl019EmbeddedKeepsOpaqueByteBoundaries(string payload) =>
        Assert.Empty(EmbeddedMessages(payload));

    [Fact]
    public void Sl019EmbeddedPropagatesNestedReadFailureAndCanReenter()
    {
        Assert.Throws<InvalidOperationException>(() =>
            EmbeddedMessages("""[{"case_id":false,"failure":true}]{"failure":true}"""));
        Assert.Equal("unledgered anomaly at $.payload", Assert.Single(EmbeddedMessages("""{"failure":true}""")));
    }

    private static string[] EmbeddedMessages(string payload)
    {
        const string path = "Evidence/D5/S0/Carrier/Embedded.run.json";
        var fixture = new RuleFixture();
        fixture.Files[path] = JsonSerializer.Serialize(new { payload }) + "\n";
        var result = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(19), fixture.Build().CurrentFacts);
        return result.Diagnostics.Where(d => d.Path == path).Select(d => d.Message).ToArray();
    }

    [Theory]
    [InlineData("tools/ci/workflows/diagnostics.yml", "failure()", "Collect exception details")]
    [InlineData(".github/workflows/diagnostics.yml", "failure()", "Retain current failure diagnostics")]
    [InlineData(".github/workflows/alternate.yaml", "${{ failure() }}", "Collect exception details")]
    [InlineData(".github/workflows/diagnostics.yml", "${{ always() && steps.check.outcome == 'failure' }}", "Inspect anomalies")]
    [InlineData(".github/workflows/diagnostics.yml", "'failure() {anomaly}'", "'Retain current failure diagnostics {anomaly}'")]
    [InlineData(".github/workflows/diagnostics.yml", "'failure() \"anomaly\"'", "'Retain current failure diagnostics \"anomaly\"'")]
    [InlineData(".github/workflows/diagnostics.yml", "'failure() {\"note\":\"drift\"'", "'Retain current failure diagnostics {\"note\":\"drift\"'")]
    [InlineData(".github/workflows/diagnostics.yml", "'failure() {\"note\":\"ok\"}'", "'Retain current failure diagnostics {\"note\":\"ok\"}'")]
    public void Sl019AcceptsActionsStepConditionsAndLabels(string path, string condition, string label)
    {
        var fixture = new RuleFixture();
        fixture.Files[path] = $"""
            jobs:
              verify:
                runs-on: ubuntu-latest
                steps:
                  - run: echo ready
                  - if: {condition}
                    name: {label}
                    run: echo diagnostics
              inspect:
                runs-on: ubuntu-latest
                steps:
                  - if: {condition}
                    name: {label}
                    run: echo diagnostics
            """ + "\n";

        var evaluation = RuleCatalog.Default.EvaluateCurrentSingle(
            RuleId.CreateKnown(19), fixture.Build().CurrentFacts);

        Assert.Empty(evaluation.Diagnostics);
    }

    [Theory]
    [InlineData("if", "'{\"anomaly\":\"drift\"}'", "unledgered anomaly")]
    [InlineData("name", "'Retain current failure diagnostics {\"anomaly\":\"drift\"}'", "unledgered anomaly")]
    [InlineData("if", "'Retain current failure diagnostics {\"anomaly\":\"drift\"'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'Retain current failure diagnostics {\"anomaly\":\"drift\"'", "unknown anomaly-bearing schema")]
    [InlineData("if", "'{\"exception\":\"drift\"'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'{\"exception\":\"drift\"'", "unknown anomaly-bearing schema")]
    [InlineData("if", "'{\"failure\":\"drift\"'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'{\"failure\":\"drift\"'", "unknown anomaly-bearing schema")]
    [InlineData("if", "'{\"tension\":\"drift\"'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'{\"tension\":\"drift\"'", "unknown anomaly-bearing schema")]
    [InlineData("if", "'{\"unresolved\":true'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'{\"unresolved\":true'", "unknown anomaly-bearing schema")]
    [InlineData("if", "'{\"anomalies\":[\"drift\"]'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'{\"anomalies\":[\"drift\"]'", "unknown anomaly-bearing schema")]
    [InlineData("if", "'{\"exceptions\":[\"drift\"]'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'{\"exceptions\":[\"drift\"]'", "unknown anomaly-bearing schema")]
    [InlineData("if", "'{\"failures\":[\"drift\"]'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'{\"failures\":[\"drift\"]'", "unknown anomaly-bearing schema")]
    [InlineData("if", "'{\"tensions\":[\"drift\"]'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'{\"tensions\":[\"drift\"]'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'Retain failure {\"kind\":\"failure\",\"state\":\"unresolved\"}'", "unledgered anomaly")]
    [InlineData("if", "'{\"kind\":\"failure\",\"state\":\"unexpected\"}'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'{\"category\":\"failure\"}'", "unknown anomaly-bearing schema")]
    [InlineData("name", "'Retain failure \"kind\":broken'", "unknown anomaly-bearing schema")]
    [InlineData("if", "'{\"kind\":\"failure\"'", "unknown anomaly-bearing schema")]
    [InlineData("if", "\n          anomaly: drift", "unledgered anomaly")]
    [InlineData("name", "\n          kind: failure\n          state: unresolved", "unledgered anomaly")]
    [InlineData("name", "\n          category: failure", "unknown anomaly-bearing schema")]
    [InlineData("payload", "failure", "unknown anomaly-bearing schema")]
    [InlineData("payload", "'Retain current failure diagnostics {\"anomaly\":\"drift\"'", "unknown anomaly-bearing schema")]
    public void Sl019StillChecksAnomalyDataInsideActionsSteps(string field, string value, string message)
    {
        var fixture = new RuleFixture();
        const string path = ".github/workflows/diagnostics.yml";
        fixture.Files[path] = "jobs:\n  verify:\n    steps:\n      - " + field + ": " + value + "\n";
        fixture.Files[path] = fixture.Files[path].Replace(": \n", ":\n", StringComparison.Ordinal);

        var evaluation = RuleCatalog.Default.EvaluateCurrentSingle(
            RuleId.CreateKnown(19), fixture.Build().CurrentFacts);

        var diagnostic = Assert.Single(evaluation.Diagnostics, item => item.Path == path);
        Assert.Equal(message + " at $.jobs.verify.steps[0]." + field, diagnostic.Message);
        Assert.Equal(AdmissionEffect.Block, diagnostic.AdmissionEffect);
    }

    [Theory]
    [InlineData("tools/ci/workflows/sub/diagnostics.yml", "jobs:\n  x:\n    steps:\n      - if: failure\n")]
    [InlineData(".github/workflows/sub/diagnostics.yml", "jobs:\n  x:\n    steps:\n      - name: failure\n")]
    [InlineData("tools/ci/workflows/diagnostics.yml", "jobs:\n  x:\n    steps:\n      - Name: failure\n")]
    [InlineData(".github/settings.yml", "jobs:\n  verify:\n    steps:\n      - name: failure\n")]
    [InlineData(".github/workflows/diagnostics.yml", "name: failure\n")]
    [InlineData(".github/workflows/diagnostics.yml", "outer:\n  jobs:\n    verify:\n      steps:\n        - name: failure\n")]
    [InlineData(".github/workflows/diagnostics.yml", "jobs:\n  - steps:\n      - name: failure\n")]
    [InlineData(".github/workflows/diagnostics.yml", "jobs:\n  verify:\n    steps:\n      name: failure\n")]
    [InlineData(".github/workflows/diagnostics.yml", "jobs:\n  verify:\n    steps:\n      - env:\n          name: failure\n")]
    [InlineData(".github/workflows/diagnostics.yml", "jobs:\n  verify:\n    steps:\n      - name:\n          - failure\n")]
    [InlineData(".github/workflows/diagnostics.yml", "jobs:\n  verify:\n    steps:\n      - name: '{\"jobs\":{\"verify\":{\"steps\":[{\"name\":\"failure\"}]}}}'\n")]
    public void Sl019DoesNotTreatOtherPositionsAsActionsStepScalars(string path, string content)
    {
        var fixture = new RuleFixture();
        fixture.Files[path] = content;

        var evaluation = RuleCatalog.Default.EvaluateCurrentSingle(
            RuleId.CreateKnown(19), fixture.Build().CurrentFacts);

        var diagnostic = Assert.Single(evaluation.Diagnostics, item => item.Path == path);
        Assert.Contains("unknown anomaly-bearing schema", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(AdmissionEffect.Block, diagnostic.AdmissionEffect);
    }
}
