using System.Collections.Immutable;
using System.Text;
using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class RuleCatalogAssociationTests
{
    [Fact]
    public void CatalogStoresEachDescriptorAndRuleInOneTypedRegistration()
    {
        var fields = typeof(RuleCatalog).GetFields(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        Assert.DoesNotContain(
            fields,
            field => field.FieldType == typeof(ImmutableArray<IRepositoryRule>));
        Assert.Single(fields, static field =>
        {
            if (!field.FieldType.IsGenericType
                || field.FieldType.GetGenericTypeDefinition() != typeof(ImmutableArray<>))
            {
                return false;
            }

            var elementType = field.FieldType.GetGenericArguments()[0];
            return elementType.GetProperty("Descriptor")?.PropertyType == typeof(RuleDescriptor)
                && elementType.GetProperty("Rule")?.PropertyType == typeof(IRepositoryRule);
        });
    }

    [Fact]
    public void EveryActiveDeltaPredicateDeclaresAnAffectedClosure()
    {
        var context = new RuleFixture().BuildScopeProbe(RawChangeSet.Create([]));
        var active = RepositoryRules.CreateRegistrations()
            .Where(static registration => registration.Descriptor.Lifecycle is RuleLifecycle.Active && registration.Rule.HasDeltaPredicate);

        foreach (var registration in active)
        {
            // A missing predicate defaults to affected, so an empty delta must exercise the closure.
            Assert.False(registration.Rule.IsAffectedBy(context),
                $"{registration.Descriptor.Id.Value} has no explicit affected closure");
        }
    }

    [Fact]
    public void EvaluateSingleStampsFindingsWithTheDescriptorPairedToTheSelectedRule()
    {
        var firstDescriptor = Descriptor(
            1,
            "first descriptor",
            DisplaySeverity.Warning,
            AdmissionEffect.Observe);
        var secondDescriptor = Descriptor(
            2,
            "second descriptor",
            DisplaySeverity.Error,
            AdmissionEffect.Block);
        var catalog = RuleCatalog.CreateForTesting(
            [
                Registration(
                    firstDescriptor,
                    FindingRule("first/path.txt", "finding from first rule")),
                Registration(
                    secondDescriptor,
                    FindingRule("second/path.txt", "finding from second rule")),
            ]);
        var context = new RuleFixture().Build();

        var first = Assert.Single(catalog.EvaluateSingle(firstDescriptor.Id, context).Diagnostics);
        var second = Assert.Single(catalog.EvaluateSingle(secondDescriptor.Id, context).Diagnostics);

        Assert.Equal(
            new Diagnostic(
                firstDescriptor.Id,
                firstDescriptor.Title,
                firstDescriptor.DisplaySeverity,
                firstDescriptor.AdmissionEffect,
                "first/path.txt",
                "finding from first rule"),
            first);
        Assert.Equal(
            new Diagnostic(
                secondDescriptor.Id,
                secondDescriptor.Title,
                secondDescriptor.DisplaySeverity,
                secondDescriptor.AdmissionEffect,
                "second/path.txt",
                "finding from second rule"),
            second);
    }

    [Fact]
    public void ExecuteStampsAUniqueFindingWithItsPairedDescriptorAcrossACompleteCatalog()
    {
        var uniqueFinding = new RuleFinding("unique/path.txt", "finding from rule seventeen");
        var registrations = Enumerable.Range(1, 23).Except([5, 16, 18])
            .Append(25).Append(26).Append(28).Append(30).Append(31).Append(32).Append(34)
            .Select(number => new RuleRegistration(
                Descriptor(
                    number,
                    $"descriptor {number}",
                    number == 17 ? DisplaySeverity.Warning : DisplaySeverity.Error,
                    number == 17 ? AdmissionEffect.Observe : AdmissionEffect.Block),
                new FakeRule(
                    static _ => false,
                    number == 17
                        ? ImmutableArray.Create(uniqueFinding)
                        : ImmutableArray<RuleFinding>.Empty)))
            .ToImmutableArray();
        var descriptors = registrations
            .Select(static registration => registration.Descriptor)
            .ToImmutableArray();
        var catalog = RuleCatalog.CreateForTesting(registrations);

        var outcome = catalog.Execute(new RuleFixture().Build());

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(outcome).Capability;
        Assert.Equal(
            descriptors
                .Where(static descriptor => descriptor.Lifecycle is RuleLifecycle.Active)
                .Select(static descriptor => descriptor.Id),
            completed.ExecutedRules);
        Assert.Equal(
            descriptors
                .Where(static descriptor => descriptor.Lifecycle is RuleLifecycle.Deferred)
                .Select(static descriptor => descriptor.Id),
            completed.DeferredRules.Select(static deferred => deferred.RuleId));
        Assert.Equal(
            new Diagnostic(
                RuleId.CreateKnown(17),
                "descriptor 17",
                DisplaySeverity.Warning,
                AdmissionEffect.Observe,
                uniqueFinding.Path,
                uniqueFinding.Message),
            Assert.Single(completed.Diagnostics));
    }

    [Fact]
    public void MeasureRuleObservesTheDefinedExecutionOrder()
    {
        var measured = ImmutableArray.CreateBuilder<RuleId>();
        var fixture = new RuleFixture();
        fixture.Baseline.Remove(RuleFixture.RingPath);
        fixture.BaselineReports.Remove(RuleFixture.RingPath);
        var context = fixture.Build(RawChangeSet.CreateWithKinds(
        [
            ("tools/StrataLint.Engine/Rules/RepositoryRules.cs", RawChangeKind.Modified),
            (RuleFixture.RingPath, RawChangeKind.Added),
        ]));

        var outcome = RuleCatalog.Default.Execute(
            context,
            (ruleId, _, evaluate) =>
            {
                measured.Add(ruleId);
                return evaluate();
            });

        Assert.IsType<RuleExecutionOutcome.Completed>(outcome);
        Assert.Equal(
            RuleCatalog.ExecutionOrder.Select(static id => id.Value),
            measured.Select(static id => id.Value));
    }

    [Fact]
    public void ExecutionOrderIsAnExactNonDuplicatedPermutationOfActiveRegistrations()
    {
        var activeIds = RepositoryRules.CreateRegistrations()
            .Where(static registration => registration.Descriptor.Lifecycle is RuleLifecycle.Active)
            .Select(static registration => registration.Descriptor.Id)
            .ToImmutableArray();
        var executionOrder = RuleCatalog.ExecutionOrder;

        Assert.DoesNotContain(activeIds.GroupBy(static id => id), static group => group.Count() > 1);
        Assert.DoesNotContain(executionOrder.GroupBy(static id => id), static group => group.Count() > 1);
        Assert.Empty(activeIds.Except(executionOrder));
        Assert.Empty(executionOrder.Except(activeIds));
    }

    [Fact]
    public void CatalogRejectsInvalidRegistrationsBeforeOrderAndCallbacks()
    {
        var context = new RuleFixture().Build();
        var registrations = RepositoryRules.CreateRegistrations();
        var first = registrations.Single(r => r.Descriptor.Id == RuleId.CreateKnown(1));
        var extra = first with { Descriptor = first.Descriptor with { Id = RuleId.CreateKnown(29) } };

        void Reject(ImmutableArray<RuleRegistration> entries, string details) =>
            AssertRejectedBeforeCallbacks(context, entries, RuleCatalog.ExecutionOrder,
                "Rule catalog is incomplete or duplicated: " + details);

        Reject(registrations.Remove(first), "missing=[SL-001] duplicated=[] unexpected=[].");
        Reject(registrations.Add(first), "missing=[] duplicated=[SL-001] unexpected=[].");
        Reject(registrations.Add(extra), "missing=[] duplicated=[] unexpected=[SL-029].");
        var other = first with { Descriptor = first.Descriptor with { Id = RuleId.CreateKnown(0) } };
        Reject([extra, other, .. registrations.Where(r => r.Descriptor.Id != RuleId.CreateKnown(2)), first, extra],
            "missing=[SL-002] duplicated=[SL-029,SL-001] unexpected=[SL-029,SL-000].");
    }

    [Fact]
    public void InvalidExecutionOrderAndMissingDeferredCaseFailBeforeCallbacks()
    {
        var context = new RuleFixture().Build();
        var registrations = RepositoryRules.CreateRegistrations();
        var order = RuleCatalog.ExecutionOrder;
        var deferred = registrations.Single(r => r.Descriptor.Id == RuleId.CreateKnown(7));
        var invalid = deferred with { Descriptor = deferred.Descriptor with { DeferredCase = null } };
        var broken = registrations.Replace(deferred, invalid);
        const string error = "Rule execution order is not an exact, non-duplicated permutation of active rules.";

        AssertRejectedBeforeCallbacks(context, registrations, order.RemoveAt(0), error);
        AssertRejectedBeforeCallbacks(context, registrations, order.Add(order[0]), error);
        AssertRejectedBeforeCallbacks(context, registrations, order.Add(deferred.Descriptor.Id), error);
        AssertRejectedBeforeCallbacks(context, broken, order.SetItem(0, order[1]), error);
        AssertRejectedBeforeCallbacks(context, broken, order, "Deferred rule SL-007 has no case id.");
    }

    private static void AssertRejectedBeforeCallbacks(DeltaRuleContext context,
        ImmutableArray<RuleRegistration> registrations, ImmutableArray<RuleId> order, string message)
    {
        var result = RuleCatalog.CreateForTesting(registrations).ExecuteInOrderForTesting(context, order,
            (_, _, _) => throw new InvalidOperationException("unexpected rule callback"),
            _ => throw new InvalidOperationException("unexpected applicability callback"));
        Assert.Equal("Rule catalog execution failed closed: " + message,
            Assert.IsType<RuleExecutionOutcome.InfrastructureFailure>(result).Message);
    }

    [Fact]
    public void ImplementationRecheckShortCircuitsOnlyEligibleDeltaCallbacks()
    {
        var context = new RuleFixture().Build(RawChangeSet.Create(
            ["tools/StrataLint.Engine/Rules/RepositoryRules.cs"]));
        var rule = new CountingUnaffectedRule();
        var scoped = RuleId.CreateKnown(34);
        var catalog = RuleCatalog.CreateForTesting(RepositoryRules.CreateRegistrations()
            .Select(r => r with { Rule = rule })
            .ToImmutableArray());
        var calls = new List<string>();
        var result = catalog.Execute(context,
            (id, _, evaluate) =>
            {
                calls.Add(id.Value);
                return evaluate();
            },
            affected =>
            {
                calls.Add("applicability");
                return affected();
            });

        Assert.Equal(RuleCatalog.ExecutionOrder.Select(id => id == scoped ? "applicability" : id.Value), calls);
        Assert.Equal(scoped, Assert.Single(Completed(result).SkippedRules));
        Assert.Equal(RuleCatalog.ExecutionOrder.Length - 1, rule.EvaluationCount);
    }

    [Fact]
    public void ApplicabilityFailureStopsBeforeRuleAndLaterCallbacks()
    {
        var context = new RuleFixture().Build(RawChangeSet.Create([]));
        var calls = 0;
        var result = RuleCatalog.Default.Execute(context,
            (_, _, _) => throw new InvalidOperationException("unexpected rule callback"),
            _ =>
            {
                calls++;
                throw new InvalidOperationException("applicability failed");
            });

        Assert.Equal(1, calls);
        Assert.Equal("Rule catalog execution failed closed: applicability failed",
            Assert.IsType<RuleExecutionOutcome.InfrastructureFailure>(result).Message);
    }

    [Fact]
    public void CanonicalAndPriorityExecutionProduceEquivalentCompletedRuleSets()
    {
        var canonicalOrder = RepositoryRules.CreateRegistrations()
            .Where(static registration => registration.Descriptor.Lifecycle is RuleLifecycle.Active)
            .Select(static registration => registration.Descriptor.Id)
            .ToImmutableArray();
        var priorityOrder = RuleCatalog.ExecutionOrder;
        Assert.False(
            canonicalOrder.SequenceEqual(priorityOrder),
            $"Priority order [{string.Join(',', priorityOrder)}] must differ from canonical order "
            + $"[{string.Join(',', canonicalOrder)}] for this equivalence test to carry evidence.");

        var observedDiagnostics = false;
        var observedExecutedInversion = false;
        foreach (var scenario in new[] { "baseline", "badge", "sorry", "shared-rule-implementation" })
        {
            var canonical = ExecuteProductionInFreshWorld(scenario, canonicalOrder).Completed;
            var priority = ExecuteProductionInFreshWorld(scenario, priorityOrder).Completed;

            AssertEquivalentCompletedRuleSets(canonical, priority);
            observedDiagnostics |= !canonical.Diagnostics.IsEmpty;
            observedExecutedInversion |=
                ContainsPartitionOrderInversion(canonicalOrder, priorityOrder, canonical.ExecutedRules);
        }

        Assert.True(observedDiagnostics, "The production scenarios must exercise at least one diagnostic.");
        Assert.True(
            observedExecutedInversion,
            "At least one executed partition must contain a canonical-to-priority inversion.");
    }

    [Fact]
    public void EquivalenceAssertionRejectsOrderDependentRulesWithFreshState()
    {
        var setterId = RuleId.CreateKnown(1);
        var finderId = RuleId.CreateKnown(2);
        var remainingIds = Enumerable.Range(1, 23).Except([5, 7, 9, 13, 14, 16, 18])
            .Append(25).Append(26).Append(28).Append(30).Append(31).Append(32).Append(34)
            .Select(RuleId.CreateKnown)
            .Where(id => id != setterId && id != finderId)
            .ToImmutableArray();
        ImmutableArray<RuleId> setterFirstOrder = [setterId, finderId, .. remainingIds];
        ImmutableArray<RuleId> finderFirstOrder = [finderId, setterId, .. remainingIds];
        var setterFirst = ExecuteOrderDependentRulesInFreshWorld(setterFirstOrder);
        var finderFirst = ExecuteOrderDependentRulesInFreshWorld(finderFirstOrder);

        Assert.Empty(setterFirst.Diagnostics);
        Assert.Single(finderFirst.Diagnostics);
        var failure = Record.Exception(() => AssertEquivalentCompletedRuleSets(setterFirst, finderFirst));
        Assert.NotNull(failure);
        Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(failure);
    }

    [Fact]
    public void ExecutionOrderDoesNotChangeCertificateFingerprintOrCatalogRoot()
    {
        var canonicalOrder = RepositoryRules.CreateRegistrations()
            .Where(static registration => registration.Descriptor.Lifecycle is RuleLifecycle.Active)
            .Select(static registration => registration.Descriptor.Id)
            .ToImmutableArray();
        var canonicalRun = ExecuteProductionInFreshWorld("baseline", canonicalOrder);
        var priorityRun = ExecuteProductionInFreshWorld("baseline", RuleCatalog.ExecutionOrder);
        var canonical = CanonicalFixedPoint.Create([1, 2, 3], "registry-fixture");

        var canonicalCertificate = AdmissionCertificate.Create(canonical, canonicalRun.Completed);
        var priorityCertificate = AdmissionCertificate.Create(canonical, priorityRun.Completed);

        Assert.Equal(
            Encoding.UTF8.GetBytes(canonicalCertificate.Fingerprint),
            Encoding.UTF8.GetBytes(priorityCertificate.Fingerprint));
        Assert.Equal(canonicalRun.Catalog.RootSha256, priorityRun.Catalog.RootSha256);
        Assert.Equal<RuleDescriptor>(
            canonicalRun.Catalog.Descriptors,
            priorityRun.Catalog.Descriptors);
    }

    [Fact]
    public void RuleCatalogDoesNotInvokeRulesUnaffectedByTheCandidateDelta()
    {
        var rule = new CountingUnaffectedRule();
        var registrations = Enumerable.Range(1, 23).Except([5, 16, 18])
            .Append(25).Append(26).Append(28).Append(30).Append(31).Append(32).Append(34)
            .Select(number => Registration(
                Descriptor(
                    number,
                    $"descriptor {number}",
                    DisplaySeverity.Error,
                    AdmissionEffect.Block),
                rule))
            .ToImmutableArray();
        var catalog = RuleCatalog.CreateForTesting(registrations);

        var outcome = catalog.Execute(new RuleFixture().Build());

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(outcome).Capability;
        Assert.Equal(0, rule.EvaluationCount);
        Assert.Empty(completed.ExecutedRules);
        var skippedProperty = typeof(CompletedRuleSet).GetProperty("SkippedRules");
        Assert.NotNull(skippedProperty);
        var skipped = Assert.IsType<ImmutableArray<RuleId>>(skippedProperty!.GetValue(completed));
        Assert.Equal(
            registrations
                .Where(static registration => registration.Descriptor.Lifecycle is RuleLifecycle.Active)
                .Select(static registration => registration.Descriptor.Id),
            skipped);
    }

    [Theory]
    [InlineData("tools/StrataLint.Engine/Rules/RepositoryRules.cs")]
    [InlineData("tools/StrataLint.Engine/Rules/FutureSharedRule.cs")]
    [InlineData("tools/StrataLint.Engine/StrataLint.Engine.csproj")]
    public void SharedRuleImplementationChangesRespectDeltaOnlyRuleScoping(string changedPath)
    {
        var context = new RuleFixture().Build(RawChangeSet.Create([changedPath]));

        var outcome = RuleCatalog.Default.Execute(context);

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(outcome).Capability;
        var active = RuleCatalog.Default.Descriptors
            .Where(static descriptor => descriptor.Lifecycle == RuleLifecycle.Active)
            .Select(static descriptor => descriptor.Id)
            .Where(static id => id != RuleId.CreateKnown(34));
        Assert.Equal(active, completed.ExecutedRules);
        Assert.Equal(RuleId.CreateKnown(34), Assert.Single(completed.SkippedRules));
    }

    [Fact]
    public void NonRuleEngineSourceChangeRetainsPerRuleScoping()
    {
        var context = new RuleFixture().Build(RawChangeSet.Create(
            ["tools/StrataLint.Engine/Snapshot/CanonicalSnapshot.cs"]));

        var outcome = RuleCatalog.Default.Execute(context);

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(outcome).Capability;
        Assert.NotEmpty(completed.ExecutedRules);
        Assert.NotEmpty(completed.SkippedRules);
    }

    [Fact]
    public void ApplicableToPreservesPairAssociationsAndCatalogOrder()
    {
        const string firstPath = "association/first.txt";
        const string secondPath = "association/second.txt";
        const string sharedPath = "association/shared.txt";
        var fixture = new RuleFixture();
        fixture.Files[firstPath] = "first\n";
        fixture.Files[secondPath] = "second\n";
        fixture.Files[sharedPath] = "shared\n";
        var evaluationContext = fixture.Build();
        var applicabilityContext = RuleApplicabilityContext.Create(
            evaluationContext.Current,
            evaluationContext.Policy);
        var firstDescriptor = Descriptor(
            1,
            "first descriptor",
            DisplaySeverity.Warning,
            AdmissionEffect.Observe);
        var secondDescriptor = Descriptor(
            2,
            "second descriptor",
            DisplaySeverity.Error,
            AdmissionEffect.Block);
        var firstRule = PredicateRule(path => path is firstPath or sharedPath);
        var secondRule = PredicateRule(path => path is secondPath or sharedPath);
        var forward = RuleCatalog.CreateForTesting(
            [Registration(firstDescriptor, firstRule), Registration(secondDescriptor, secondRule)]);
        var reordered = RuleCatalog.CreateForTesting(
            [Registration(secondDescriptor, secondRule), Registration(firstDescriptor, firstRule)]);

        Assert.Equal(
            new[] { firstDescriptor },
            forward.ApplicableTo(Artifact(evaluationContext, firstPath), applicabilityContext));
        Assert.Equal(
            new[] { secondDescriptor },
            forward.ApplicableTo(Artifact(evaluationContext, secondPath), applicabilityContext));
        Assert.Equal(
            new[] { firstDescriptor, secondDescriptor },
            forward.ApplicableTo(Artifact(evaluationContext, sharedPath), applicabilityContext));

        Assert.Equal(
            new[] { firstDescriptor },
            reordered.ApplicableTo(Artifact(evaluationContext, firstPath), applicabilityContext));
        Assert.Equal(
            new[] { secondDescriptor },
            reordered.ApplicableTo(Artifact(evaluationContext, secondPath), applicabilityContext));
        Assert.Equal(
            new[] { secondDescriptor, firstDescriptor },
            reordered.ApplicableTo(Artifact(evaluationContext, sharedPath), applicabilityContext));
    }

    [Fact]
    public void DescriptorProjectionAndCatalogRootDependOnlyOnOrderedDescriptors()
    {
        var firstDescriptor = Descriptor(
            1,
            "first descriptor",
            DisplaySeverity.Warning,
            AdmissionEffect.Observe);
        var secondDescriptor = Descriptor(
            2,
            "second descriptor",
            DisplaySeverity.Error,
            AdmissionEffect.Block);
        var descriptors = ImmutableArray.Create(firstDescriptor, secondDescriptor);
        var first = RuleCatalog.CreateForTesting(
            [
                Registration(firstDescriptor, PredicateRule(static _ => true)),
                Registration(secondDescriptor, PredicateRule(static _ => false)),
            ]);
        var differentRules = RuleCatalog.CreateForTesting(
            [
                Registration(
                    firstDescriptor,
                    FindingRule("different/first.txt", "different first finding")),
                Registration(
                    secondDescriptor,
                    FindingRule("different/second.txt", "different second finding")),
            ]);
        var reordered = RuleCatalog.CreateForTesting(
            [
                Registration(secondDescriptor, PredicateRule(static _ => false)),
                Registration(firstDescriptor, PredicateRule(static _ => true)),
            ]);

        Assert.Equal(new[] { firstDescriptor, secondDescriptor }, first.Descriptors);
        Assert.Equal(first.RootSha256, differentRules.RootSha256);
        Assert.Equal(new[] { secondDescriptor, firstDescriptor }, reordered.Descriptors);
        Assert.NotEqual(first.RootSha256, reordered.RootSha256);
    }

    [Fact]
    public void DefaultCatalogRootMatchesCharacterizedRegressionValue()
    {
        Assert.Equal(
            "sha256:eedcc3ef24a9055fd3186aa53d609a75f8d8f8321d81b938bd83a18b43e7ce3a",
            RuleCatalog.Default.RootSha256);
    }

    private static CurrentRuleContext StatusContext(
        ImmutableDictionary<RepoPath, RepositoryFile> files, ValidatedPolicy policy, params string[] selected) =>
        CurrentRuleContext.CreateWithoutLean(RepositorySnapshot.Create(files), policy, null,
            CurrentRuleSelection.Create(RuleCatalog.Default.CurrentPredicateIds.Select(id => id.Value).ToArray(), selected));

    [Fact]
    public void Sl006PreservesApplicabilityAndCurrentOnlyRegistration()
    {
        var id = RuleId.CreateKnown(6);
        var rule = RepositoryRules.CreateRegistrations().Single(r => r.Descriptor.Id == id).Rule;
        var delta = new RuleFixture().BuildScopeProbe(RawChangeSet.Create([]));
        var probe = RuleApplicabilityContext.Create(delta.Current, delta.Policy);
        Assert.True(rule.HasCurrentPredicate);
        Assert.False(rule.HasDeltaPredicate);
        Assert.Empty(RuleCatalog.Default.EvaluateDeltaSingle(id, delta).Diagnostics);
        Assert.Equal("Badges", Assert.Single(rule.FindingEdges).MemberName);
        string[] included = ["D5/a", "Blueprint/a.scribe.cs", "Evidence/a", "Library/a", "Papers/a", "Chronicle/a"];
        string[] excluded = ["D50/a", "blueprint/a", "Meta/Evidence/a", "Library", "PapersOld/a", "Reg/a"];
        var files = included.Concat(excluded).Select(RepoPath.CreateKnown)
            .ToImmutableDictionary(path => path, path => new RepositoryFile(path, [], "〔已证〕 status: open"));
        foreach (var (path, file) in files)
            Assert.Equal(included.Contains(path.Value), rule.AppliesTo(file, probe));

        var current = StatusContext(files, delta.Policy, id.Value);
        var observed = files.Keys.Where(path => included.Contains(path.Value)).Select(path =>
            new Diagnostic(id, "Generated status", DisplaySeverity.Error, AdmissionEffect.Block, path.Value,
                "hand-written status badge is forbidden")).ToArray();
        Assert.Equal(observed, RuleCatalog.Default.EvaluateCurrentSingle(id, current).Diagnostics);
        var result = Completed(RuleCatalog.Default.ExecuteCurrent(current));
        Assert.Equal(id, Assert.Single(result.ExecutedRules));
        Assert.Equal(observed.OrderBy(d => d.Path, StringComparer.Ordinal), result.Diagnostics);
    }

    [Fact]
    public void Sl006ReadsExactUtf16TextAndPreservesInvariantRegexAlternatives()
    {
        var policy = new RuleFixture().Build().Policy;
        var key = RepoPath.CreateKnown("Library/test");
        var other = RepoPath.CreateKnown("notes/outside");
        string[] hits =
        [
            "状态 \t：\u000b已证", "状态\u0085:\u3000承典", "状态:条件", "状态：开放", "x〔已证〕y",
            "〔承典〕", "〔条件〕", "〔开放〕", "sTaTuS\u2028:\u2029ProVen", "status:admitted",
            "status:conditionality", "\ud800\0STATUS:OPENness\udfff", "status:bad status:open",
            "状态" + new string('\t', 32768) + "：" + new string('\u200a', 32768) + "条件",
        ];
        string[] misses =
        [
            "", "ſtatus:open", "STATUS:ADMİTTED", "status:admıtted", "status：open", "status:已证",
            "状态:open", "〔 已证〕", "〔已证 〕", "〔已证", "状 态：开放", "状态:\u200b开放",
            "status\u001c:proven", "status:\ud800open", "status\0:open", "status:\ufeffopen",
        ];
        foreach (var text in hits.Concat(misses))
        {
            var file = new RepositoryFile(other, [255], text);
            var files = ImmutableDictionary<RepoPath, RepositoryFile>.Empty.Add(key, file);
            var context = StatusContext(files, policy, "SL-006");
            var result = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(6), context);
            if (hits.Contains(text)) Assert.Equal(key.Value, Assert.Single(result.Diagnostics).Path);
            else Assert.Empty(result.Diagnostics);
        }
    }

    [Fact]
    public void Sl006SkipsIrrelevantDecodingAndPropagatesTheFirstLazyFailureAfterAHit()
    {
        var id = RuleId.CreateKnown(6);
        var policy = new RuleFixture().Build().Policy;
        var outside = RepoPath.CreateKnown("notes/x");
        var opaque = RepoPath.CreateKnown("Library/binary");
        var files = ImmutableDictionary<RepoPath, RepositoryFile>.Empty
            .Add(outside, new RepositoryFile(outside, [255], false, null))
            .Add(opaque, new RepositoryFile(opaque, [255], true, null));
        var clean = StatusContext(files, policy, id.Value);
        Assert.Empty(RuleCatalog.Default.EvaluateCurrentSingle(id, clean).Diagnostics);

        var ordered = Enumerable.Range(0, 3).Select(i => RepoPath.CreateKnown($"Library/{i}"))
            .ToImmutableDictionary(path => path, path => new RepositoryFile(path, [], "status: open"));
        var keys = ordered.Keys.ToArray();
        var broken = ordered.SetItem(keys[1], new RepositoryFile(keys[1], [255], false, null))
            .SetItem(keys[2], new RepositoryFile(keys[2], [254], false, null));
        Assert.Equal(keys, broken.Keys);
        var skipped = Completed(RuleCatalog.Default.ExecuteCurrent(StatusContext(broken, policy)));
        Assert.Contains(id, skipped.SkippedRules);
        var selected = StatusContext(broken, policy, id.Value);
        var error = Assert.Throws<DecoderFallbackException>(() => RuleCatalog.Default.EvaluateCurrentSingle(id, selected));
        Assert.Same(error, Assert.Throws<DecoderFallbackException>(() => broken[keys[1]].Text));
        Assert.Equal("Rule catalog execution failed closed: " + error.Message,
            Assert.IsType<RuleExecutionOutcome.InfrastructureFailure>(RuleCatalog.Default.ExecuteCurrent(selected)).Message);
        Assert.Equal(3, RuleCatalog.Default.EvaluateCurrentSingle(id, StatusContext(ordered, policy, id.Value)).Diagnostics.Length);
    }

    private static CompletedRuleSet Completed(RuleExecutionOutcome outcome) =>
        Assert.IsType<RuleExecutionOutcome.Completed>(outcome).Capability;

    private static (RuleCatalog Catalog, CompletedRuleSet Completed) ExecuteProductionInFreshWorld(
        string scenario,
        ImmutableArray<RuleId> executionOrder)
    {
        var registrations = RepositoryRules.CreateRegistrations();
        var catalog = RuleCatalog.CreateForTesting(registrations);
        var fixture = new RuleFixture();
        DeltaRuleContext context;
        if (scenario == "shared-rule-implementation")
        {
            context = fixture.Build(RawChangeSet.Create(
                ["tools/StrataLint.Engine/Rules/RepositoryRules.cs"]));
        }
        else
        {
            if (scenario != "baseline")
            {
                fixture.Apply(scenario);
            }

            context = fixture.Build();
        }

        return (catalog, Completed(catalog.ExecuteInOrderForTesting(context, executionOrder)));
    }

    private static CompletedRuleSet ExecuteOrderDependentRulesInFreshWorld(
        ImmutableArray<RuleId> executionOrder)
    {
        var state = new OrderDependentState();
        var registrations = Enumerable.Range(1, 23).Except([5, 16, 18])
            .Append(25).Append(26).Append(28).Append(30).Append(31).Append(32).Append(34)
            .Select(number => new RuleRegistration(
                Descriptor(number, $"descriptor {number}", DisplaySeverity.Error, AdmissionEffect.Block),
                number switch
                {
                    1 => new StateSettingRule(state),
                    2 => new FindingWhileStateUnsetRule(state),
                    _ => new FakeRule(static _ => false, []),
                }))
            .ToImmutableArray();
        var catalog = RuleCatalog.CreateForTesting(registrations);
        var context = new RuleFixture().Build(RawChangeSet.Create(
            ["tools/StrataLint.Engine/Rules/RepositoryRules.cs"]));
        return Completed(catalog.ExecuteInOrderForTesting(context, executionOrder));
    }

    private static void AssertEquivalentCompletedRuleSets(
        CompletedRuleSet canonical,
        CompletedRuleSet priority)
    {
        Assert.Equal<Diagnostic>(NormalizeDiagnostics(canonical), NormalizeDiagnostics(priority));
        Assert.Equal(
            canonical.DeferredRules.Select(static rule =>
                $"{rule.RuleId.Value}:{rule.CaseId.Value}:{rule.Title}"),
            priority.DeferredRules.Select(static rule =>
                $"{rule.RuleId.Value}:{rule.CaseId.Value}:{rule.Title}"));
        Assert.Equal(
            canonical.ExecutedRules.Select(static id => id.Value),
            priority.ExecutedRules.Select(static id => id.Value));
        Assert.Equal(
            canonical.SkippedRules.Select(static id => id.Value),
            priority.SkippedRules.Select(static id => id.Value));
    }

    private static bool ContainsPartitionOrderInversion(
        ImmutableArray<RuleId> canonicalOrder,
        ImmutableArray<RuleId> priorityOrder,
        ImmutableArray<RuleId> partition)
    {
        var partitionIds = partition.ToImmutableHashSet();
        return !canonicalOrder.Where(partitionIds.Contains)
            .SequenceEqual(priorityOrder.Where(partitionIds.Contains));
    }

    private static ImmutableArray<Diagnostic> NormalizeDiagnostics(CompletedRuleSet completed) =>
        completed.Diagnostics
            .OrderBy(static diagnostic => diagnostic.RuleId.Value, StringComparer.Ordinal)
            .ThenBy(static diagnostic => diagnostic.Path, StringComparer.Ordinal)
            .ThenBy(static diagnostic => diagnostic.Message, StringComparer.Ordinal)
            .ToImmutableArray();

    private static RuleDescriptor Descriptor(
        int number,
        string title,
        DisplaySeverity displaySeverity,
        AdmissionEffect admissionEffect)
    {
        var deferredCase = number is 7 or 9 or 13 or 14
            ? CaseId.CreateKnown($"D5-T{number:0000}")
            : null;
        return new(
            RuleId.CreateKnown(number),
            title,
            displaySeverity,
            $"category-{number}",
            admissionEffect,
            deferredCase is null ? RuleLifecycle.Active : RuleLifecycle.Deferred,
            deferredCase);
    }

    private static IRepositoryRule FindingRule(string path, string message) =>
        new FakeRule(static _ => false, [new RuleFinding(path, message)]);

    private static RuleRegistration Registration(
        RuleDescriptor descriptor,
        IRepositoryRule rule) =>
        new(descriptor, rule);

    private static IRepositoryRule PredicateRule(Func<string, bool> predicate) =>
        new FakeRule(file => predicate(file.Path.Value), ImmutableArray<RuleFinding>.Empty);

    private static RepositoryFile Artifact(DeltaRuleContext context, string path) =>
        context.Current.Files.Single(pair => pair.Key.Value == path).Value;

    private sealed class FakeRule(
        Func<RepositoryFile, bool> appliesTo,
        ImmutableArray<RuleFinding> findings) : IRepositoryRule
    {
        public bool AppliesTo(RepositoryFile artifact, RuleApplicabilityContext context) =>
            appliesTo(artifact);

        public ImmutableArray<RuleFinding> EvaluateCurrent(CurrentRuleContext context) => findings;
    }

    private sealed class CountingUnaffectedRule : IRepositoryRule
    {
        public bool HasCurrentPredicate => false;
        public bool HasDeltaPredicate => true;
        internal int EvaluationCount { get; private set; }

        public bool AppliesTo(RepositoryFile artifact, RuleApplicabilityContext context) => false;

        public bool IsAffectedBy(DeltaRuleContext context) => false;

        public ImmutableArray<RuleFinding> EvaluateDelta(DeltaRuleContext context)
        {
            EvaluationCount++;
            return [];
        }
    }

    private sealed class OrderDependentState
    {
        internal bool IsSet { get; set; }
    }

    private sealed class StateSettingRule(OrderDependentState state) : IRepositoryRule
    {
        public bool AppliesTo(RepositoryFile artifact, RuleApplicabilityContext context) => true;

        public ImmutableArray<RuleFinding> EvaluateCurrent(CurrentRuleContext context)
        {
            state.IsSet = true;
            return [];
        }
    }

    private sealed class FindingWhileStateUnsetRule(OrderDependentState state) : IRepositoryRule
    {
        public bool AppliesTo(RepositoryFile artifact, RuleApplicabilityContext context) => true;

        public ImmutableArray<RuleFinding> EvaluateCurrent(CurrentRuleContext context) =>
            state.IsSet
                ? []
                : [new RuleFinding("synthetic/order-dependent.txt", "state was unset")];
    }
}
