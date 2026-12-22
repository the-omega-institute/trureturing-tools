using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class ControlledDomainTests
{
    [Fact]
    public void ScopeAndFindingsPreservePathDepthLabelsAndOriginalOrder()
    {
        var fixture = new RuleFixture();
        var expected = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var prefix in new[] { "D5", "Blueprint/D5", "Evidence/D5" })
        foreach (var layer in new[] { "S0", "S1", "S2", "S3", "S4" })
        {
            var label = prefix == "Blueprint/D5" ? "mirror domain" : "domain";
            expected[$"{prefix}/{layer}/Phase/Sub/file"] =
                layer == "S1" ? null : $"domain Phase belongs to S1, not {layer}";
            expected[$"{prefix}/{layer}/Carrier/file"] =
                layer == "S0" ? null : $"domain Carrier belongs to S0, not {layer}";
            foreach (var name in new[] { "phase", "Missing", "a\U00010000" })
                expected[$"{prefix}/{layer}/{name}/file.txt"] = $"{label} '{name}' is not controlled";
        }
        string[] outside = ["D5/S0/Phase", "Blueprint/D5/S0/Phase", "Evidence/D5/S0/Phase",
            "D5/S5/Phase/file", "D5/S00/Phase/file", "d5/S0/Phase/root", "D5/s0/Phase/layer",
            "Evidence/D6/S0/Phase/file", "Library/D5/S0/Phase/file", "Blueprint/X/D5/S0/Phase/file"];
        foreach (var path in expected.Keys.Concat(outside)) fixture.Files[path] = "";
        var context = fixture.BuildScopeProbe(RawChangeSet.Create([]));
        var scope = RuleApplicabilityContext.Create(context.Current, context.Policy);
        var rule = RuleId.CreateKnown(11);
        foreach (var path in expected.Keys.Concat(outside))
        {
            var file = context.Current.Files[RepoPath.CreateKnown(path)];
            Assert.Equal(expected.ContainsKey(path), RuleCatalog.Default.ApplicableTo(file, scope).Any(d => d.Id == rule));
        }
        var diagnostics = RuleCatalog.Default.EvaluateCurrentSingle(rule, context.CurrentFacts).Diagnostics;
        Assert.Equal(context.Current.Files.Keys.Select(path => path.Value)
                .Where(path => expected.GetValueOrDefault(path) is not null),
            diagnostics.Select(d => d.Path));
        Assert.All(diagnostics, d =>
        {
            Assert.Equal(expected[d.Path], d.Message);
            Assert.Equal(AdmissionEffect.Block, d.AdmissionEffect);
            Assert.Equal(DisplaySeverity.Error, d.DisplaySeverity);
        });
        Assert.Empty(RuleCatalog.Default.EvaluateDeltaSingle(rule, context).Diagnostics);
    }
}
