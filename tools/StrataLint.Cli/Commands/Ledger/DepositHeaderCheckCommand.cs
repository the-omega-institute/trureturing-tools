using System.Text.Json;
using StrataLint.Engine;

namespace StrataLint.Cli;

internal static class DepositHeaderCheckCommand
{
    private static readonly RuleId HeaderRuleId = RuleId.CreateKnown(12);

    internal static ExplicitCommandResult Run(
        IRepositoryGateway repository,
        ILeanReportSource leanReportSource,
        IReadOnlyList<string> arguments,
        bool includePeers = false,
        bool includeUtility = false)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(leanReportSource);
        ArgumentNullException.ThrowIfNull(arguments);
        var prepare = arguments.Count == 5 && arguments[4] == "--prepare-header";
        if (!TryParseTarget(prepare ? arguments.Take(4).ToArray() : arguments, out var target, out var protectedBase))
        {
            return Usage();
        }

        try
        {
            var revision = repository.ResolveFrozenRevision(protectedBase!.ToLowerInvariant()).Revision;
            var targetPath = RepoPath.CreateKnown(target);
            var statePath = FrozenStatePath.FromModulePath(targetPath);
            var baseline = Decode(repository.ReadTrackedRevision(revision,
                [":(literal)" + target, ":(literal)" + statePath.Value]));
            var currentRaw = repository.ReadCurrentHost(
                [":(glob)D5/**/*.lean", ":(glob)Reg/**/*.lean", "Trureturing.lean",
                    "Meta/FILEMAP.toml", ":(glob)Meta/FILEMAP.*.toml", "Meta/domains.yaml"]);
            var current = Decode(currentRaw);
            if (!current.TryGetFile(target, out var targetFile))
            {
                throw new InvalidOperationException($"deposit target does not exist: {target}");
            }

            var policy = LoadPolicy(current);
            var applicable = RuleCatalog.Default.ApplicableTo(
                targetFile,
                RuleApplicabilityContext.Create(current, policy));
            if (!applicable.Any(descriptor => descriptor.Id == HeaderRuleId))
            {
                throw new InvalidOperationException(
                    $"deposit target is outside the registered SL-012 scope: {target}");
            }

            if (prepare)
            {
                return Prepare(targetFile, protectedBase!, current, baseline, statePath, leanReportSource,
                    includePeers || includeUtility, includeUtility);
            }

            var context = CurrentRuleContext.Create(current, policy, AcceptedLeanClosure.CreateWithoutReport());
            var evaluation = RuleCatalog.Default.EvaluateCurrentSingle(HeaderRuleId, context);
            var diagnostics = evaluation.Diagnostics.Where(diagnostic => diagnostic.Path == target).ToArray();
            if (diagnostics.Length > 0)
            {
                return new ExplicitCommandResult(
                    1,
                    string.Concat(diagnostics.Select(diagnostic => diagnostic.Render() + "\n")),
                    string.Empty);
            }

            return CheckUtility(targetFile, current, baseline, statePath, leanReportSource)
                ?? new ExplicitCommandResult(
                0,
                $"DEPOSIT_HEADER_CHECKED {HeaderRuleId.Value} {target}\n",
                string.Empty);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException
                or FormatException
                or ArgumentException
                or IOException)
        {
            return new ExplicitCommandResult(
                2,
                string.Empty,
                $"DEPOSIT_HEADER_CHECK_INVALID {exception.Message}\n");
        }
    }

    private static ExplicitCommandResult Prepare(
        RepositoryFile file, string protectedBase, RepositorySnapshot current, RepositorySnapshot baseline,
        RepoPath statePath, ILeanReportSource source, bool peers, bool includeUtility)
    {
        // Send the original lines even for malformed headers. The packaged caller
        // owns SL-012 and must be able to reject before reporting utility errors.
        var lines = file.Text.Split('\n', 8).Take(7).ToArray();
        var gid = lines[0].StartsWith("/- GID: ", StringComparison.Ordinal)
            ? lines[0]["/- GID: ".Length..].Trim() : string.Empty;
        var candidates = new List<object>();
        if (peers)
        {
            // The consumer decides which current headers are canonical. A matching
            // path never needs a peer lookup. Only materialize matching candidates.
            if (gid.Length != 0 && file.Path.Value != gid + ".lean")
            {
                foreach (var (path, candidate) in RepositoryRules.FormalFiles(current))
                {
                    if (path.Value == file.Path.Value || !HasGid(candidate, gid)) continue;
                    candidates.Add(new { path = path.Value, lines = candidate.Text.Split('\n', 8).Take(7) });
                }
            }
            if (includeUtility)
            {
                return new ExplicitCommandResult(0, JsonSerializer.Serialize(new
                {
                    target = file.Path.Value, protectedBase, lines, peers = candidates,
                    inputs = UtilityInputs(file, current, baseline, statePath, source),
                }) + "\n", string.Empty);
            }
        }

        string utility;
        string detail;
        try
        {
            var failure = CheckUtility(file, current, baseline, statePath, source);
            utility = failure is null ? "accepted" : "rejected";
            detail = failure?.Output ?? string.Empty;
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or FormatException or ArgumentException or IOException)
        {
            utility = "invalid";
            detail = $"DEPOSIT_HEADER_CHECK_INVALID {exception.Message}\n";
        }

        if (peers)
        {
            return new ExplicitCommandResult(0, JsonSerializer.Serialize(new
            {
                target = file.Path.Value, protectedBase, lines, peers = candidates, utility, detail,
            }) + "\n", string.Empty);
        }

        var validGid = Gid.TryParse(gid, out _);
        var otherOwner = validGid && RepositoryRules.FormalFiles(current).Any(item =>
            item.Path.Value != file.Path.Value && RepositoryRules.TryHeader(item.File, out var peer)
            && peer.Gid == gid);
        return new ExplicitCommandResult(0, JsonSerializer.Serialize(new
        {
            target = file.Path.Value, protectedBase, lines, validGid, otherOwner, utility, detail,
        }) + "\n", string.Empty);
    }

    private static object UtilityInputs(RepositoryFile file, RepositorySnapshot current,
        RepositorySnapshot baseline, RepoPath statePath, ILeanReportSource source)
    {
        var frozen = baseline.Files.ContainsKey(statePath);
        var previous = !frozen && baseline.Files.TryGetValue(file.Path, out var old) ? old.Text : null;
        LeanAxiomReport? report = null;
        var modules = new HashSet<RepoPath> { file.Path };
        var readTasks = false;
        // Avoid opening the report for a protected pin or a malformed utility.
        // Both the original text and the report facts go to the Rust consumer.
        if (!frozen && RepositoryRules.TryHeader(file.Text, out var header)
            && UtilitySyntax.TryParse(header.Utility, out var parsed, out _))
        {
            foreach (var gid in UtilityDeclarationValidator.DeclarationReferences(parsed!))
                modules.Add(gid.Path);
            readTasks = parsed!.BasisTarget?.Kind == UtilityTargetKind.Task;
            try
            {
                report = LeanReportSourceScope.Load(source, current, [file.Path]);
            }
            catch (Exception exception) when (exception is InvalidOperationException or FormatException
                or ArgumentException or IOException or InvalidDataException)
            {
                // Absent report and absent module produce different diagnostics.
            }
        }
        var tasks = new List<object>();
        if (report is not null && readTasks)
        {
            foreach (var (path, module) in RepositoryRules.FormalFiles(current))
            {
                foreach (var code in UtilityDeclarationValidator.TaskDeclarations(module))
                    tasks.Add(new { path = path.Value, code });
            }
        }
        return new
        {
            frozen, previous, tasks, current = frozen ? null : file.Text,
            report = report?.Files.Where(pair => modules.Contains(pair.Key)).Select(pair => new
            {
                path = pair.Key.Value,
                error = pair.Value.Error is not null,
                declarations = pair.Value.Declarations.Select(declaration => new
                {
                    name = declaration.Name, kind = declaration.Kind,
                    included = declaration.IncludeInStatement, axioms = declaration.Axioms,
                }),
                refutation = pair.Value.Refutation is { } evidence ? new
                {
                    claim = evidence.ClaimGid, result = evidence.ResultGid,
                    closed = evidence.IsClosedNegation,
                } : null,
            }),
        };
    }

    private static bool HasGid(RepositoryFile candidate, string gid)
    {
        const string prefix = "/- GID: ";
        var bytes = candidate.RawBytes.AsSpan();
        var end = bytes.IndexOf((byte)'\n');
        if (end < 0 || !bytes.StartsWith("/- GID: "u8)) return false;
        return System.Text.Encoding.UTF8.GetString(bytes[prefix.Length..end]).Trim() == gid;
    }

    private static ExplicitCommandResult? CheckUtility(
        RepositoryFile targetFile, RepositorySnapshot current, RepositorySnapshot baseline,
        RepoPath statePath, ILeanReportSource leanReportSource)
    {
        if (baseline.Files.ContainsKey(statePath))
        {
            return null;
        }

        _ = RepositoryRules.TryHeader(targetFile.Text, out var header);
        var validation = UtilityDeclarationValidator.Validate(
            UtilityValidationPhase.PreDeposit,
            targetFile.Path,
            header.Utility,
            current,
            () => LeanReportSourceScope.Load(leanReportSource, current, [targetFile.Path]));
        if (!validation.IsAccepted)
        {
            return UtilityFailure(targetFile.Path.Value, validation);
        }

        if (baseline.Files.TryGetValue(targetFile.Path, out var previous)
            && UtilityDeclarationValidator.IsClassificationDowngrade(previous, targetFile))
        {
            return UtilityFailure(targetFile.Path.Value, new UtilityValidationResult(validation.Declaration,
                UtilityValidationFailure.ClassificationDowngrade, "reason=ordinary-body-unchanged"));
        }

        return null;
    }

    private static ValidatedPolicy LoadPolicy(RepositorySnapshot snapshot)
    {
        if (!snapshot.TryGetFile("Meta/FILEMAP.toml", out _)
            || !snapshot.TryGetFile("Meta/domains.yaml", out _))
        {
            throw new InvalidOperationException(
                "current snapshot lacks Meta/FILEMAP.toml or Meta/domains.yaml");
        }

        return RepositoryPolicyLoader.Load(snapshot) switch
        {
            PolicyLoadOutcome.Accepted accepted => accepted.Policy,
            PolicyLoadOutcome.InfrastructureFailure failure =>
                throw new InvalidOperationException(failure.Message),
        };
    }

    private static RepositorySnapshot Decode(RawRepositorySnapshot raw) =>
        SnapshotDecoder.Decode(raw) switch
        {
            SnapshotDecodeOutcome.Decoded decoded => decoded.Snapshot,
            SnapshotDecodeOutcome.InfrastructureFailure failure =>
                throw new InvalidOperationException(failure.Message),
        };

    private static bool TryParseTarget(IReadOnlyList<string> arguments, out string target, out string? protectedBase)
    {
        target = string.Empty;
        protectedBase = null;
        if (arguments.Count != 4
            || !string.Equals(arguments[0], "--target", StringComparison.Ordinal)
            || !RepoPath.TryCreate(arguments[1], out var path)
            || arguments[2] != "--protected-base"
            || arguments[3].Length is not (40 or 64)
            || !arguments[3].All(char.IsAsciiHexDigit))
        {
            return false;
        }

        target = path.Value;
        protectedBase = arguments[3];
        return true;
    }

    private static ExplicitCommandResult Usage() => new(
        2,
        string.Empty,
        "USAGE: StrataLint deposit-header-check --target D5/.../*.lean --protected-base COMMIT_SHA\n");

    private static ExplicitCommandResult UtilityFailure(
        string module,
        UtilityValidationResult validation) =>
        new(
            1,
            $"{DepositFailureCode(validation.Failure)} module={module}"
                + (validation.Detail.Length == 0 ? "\n" : $" {validation.Detail}\n"),
            string.Empty);

    private static string DepositFailureCode(UtilityValidationFailure failure) => failure switch
    {
        UtilityValidationFailure.Missing => "DEPOSIT_HEADER_UTILITY_MISSING",
        UtilityValidationFailure.Syntax => "DEPOSIT_HEADER_UTILITY_SYNTAX",
        UtilityValidationFailure.InstanceMissing => "DEPOSIT_HEADER_UTILITY_INSTANCE_MISSING",
        UtilityValidationFailure.PremisesMissing => "DEPOSIT_HEADER_UTILITY_PREMISES_MISSING",
        UtilityValidationFailure.InputUnknown => "DEPOSIT_HEADER_UTILITY_INPUT_UNKNOWN",
        UtilityValidationFailure.TargetDangling => "DEPOSIT_HEADER_UTILITY_TARGET_DANGLING",
        UtilityValidationFailure.ConsumerUnreachable =>
            "DEPOSIT_HEADER_UTILITY_CONSUMER_UNREACHABLE",
        UtilityValidationFailure.OrdinaryInstanceForbidden => "DEPOSIT_HEADER_UTILITY_ORDINARY_INSTANCE_BANNED",
        UtilityValidationFailure.ClassificationDowngrade => "DEPOSIT_HEADER_UTILITY_CLASSIFICATION_DOWNGRADE",
        UtilityValidationFailure.RefutationInvalid => "DEPOSIT_HEADER_UTILITY_REFUTATION_INVALID",
        UtilityValidationFailure.RefutationEvidenceMissing => "DEPOSIT_HEADER_UTILITY_REFUTATION_EVIDENCE_MISSING",
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };
}
