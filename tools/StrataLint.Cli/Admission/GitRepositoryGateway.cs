using StrataLint.Runtime;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using StrataLint.Engine;

namespace StrataLint.Cli;

internal interface IGitProcessRunner
{
    StreamedProcessOutput<T> RunStreaming<T>(string fileName, IReadOnlyList<string> arguments,
        string workingDirectory, TimeSpan timeout, int maximumErrorBytes,
        Func<Stream, CancellationToken, Task<T>> readStandardOutput, ReadOnlyMemory<byte> standardInput = default)
    {
        var result = Run(fileName, arguments, workingDirectory, timeout, int.MaxValue, standardInput);
        using var stream = new MemoryStream(result.StandardOutput, writable: false);
        return new StreamedProcessOutput<T>(result.ExitCode,
            readStandardOutput(stream, CancellationToken.None).GetAwaiter().GetResult(), result.StandardError);
    }

    ProcessOutput Run(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        int maximumOutputBytes = GitRepositoryGateway.DefaultGitOutputBytes,
        ReadOnlyMemory<byte> standardInput = default);
}

internal sealed class ProductionGitProcessRunner : IGitProcessRunner
{
    public StreamedProcessOutput<T> RunStreaming<T>(string fileName, IReadOnlyList<string> arguments,
        string workingDirectory, TimeSpan timeout, int maximumErrorBytes,
        Func<Stream, CancellationToken, Task<T>> readStandardOutput, ReadOnlyMemory<byte> standardInput = default) =>
        BoundedProcessRunner.RunStreaming(fileName, arguments, workingDirectory, timeout,
            maximumErrorBytes, readStandardOutput, standardInput);

    public ProcessOutput Run(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        int maximumOutputBytes = GitRepositoryGateway.DefaultGitOutputBytes,
        ReadOnlyMemory<byte> standardInput = default) =>
        BoundedProcessRunner.Run(
            fileName,
            arguments,
            workingDirectory,
            timeout,
            maximumOutputBytes,
            standardInput);
}

internal sealed partial class GitRepositoryGateway : IRepositoryGateway
{
    internal const int DefaultGitOutputBytes = 64 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly string root;
    private readonly IGitProcessRunner processRunner;
    private readonly string gitExecutable;
    private readonly TimeSpan gitTimeout;
    private readonly string admissionExecutable;

    internal GitRepositoryGateway(string root)
        : this(root, new ProductionGitProcessRunner(), "git", TimeSpan.FromSeconds(120))
    {
    }

    internal GitRepositoryGateway(
        string root,
        IGitProcessRunner processRunner,
        string gitExecutable)
        : this(root, processRunner, gitExecutable, TimeSpan.FromSeconds(120))
    {
    }

    internal GitRepositoryGateway(
        string root,
        IGitProcessRunner processRunner,
        string gitExecutable,
        TimeSpan gitTimeout,
        string? admissionExecutable = null)
    {
        this.root = Path.GetFullPath(root);
        this.processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        this.gitExecutable = string.IsNullOrWhiteSpace(gitExecutable)
            ? throw new ArgumentException("Git executable is required", nameof(gitExecutable))
            : gitExecutable;
        this.gitTimeout = gitTimeout > TimeSpan.Zero
            ? gitTimeout
            : throw new ArgumentOutOfRangeException(nameof(gitTimeout));
        this.admissionExecutable = admissionExecutable
            ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "trureturing-admission"));
    }

    public AdmissionTopologyOutcome InspectAdmissionTopology()
    {
        var (defaultBranch, defaultHead) = ParseRemoteDefaultHead(
            GitText("ls-remote", "--symref", "origin", "HEAD"));
        var commit = GitRaw(new[] { "cat-file", "-e", $"{defaultHead}^{{commit}}" }, allowNonzero: true);
        if (commit.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"origin/{defaultBranch} at {defaultHead} is not available locally; fetch the default branch before topology verification");
        }

        // Observe only the installed default-branch contract. This query does not gate
        // check-current/check-delta; those remain runnable while the new workflow lands.
        var workflowObject = $"{defaultHead}:{AdmissionWorkflowTopology.WorkflowPath}";
        var objectType = GitRaw(new[] { "cat-file", "-t", workflowObject }, allowNonzero: true);
        if (objectType.ExitCode != 0
            || !string.Equals(
                StrictUtf8.GetString(objectType.StandardOutput).Trim(),
                "blob",
                StringComparison.Ordinal))
        {
            return new AdmissionTopologyOutcome.BootstrapNotActive(defaultBranch);
        }

        var workflow = GitBytes("cat-file", "blob", workflowObject);
        (string? Pin, string? Definition) ReadReleasedGate()
        {
            var snapshot = GitRepositorySnapshotReader.ReadRevision(root, defaultHead,
                [ToolsRelease.PinPath, CiWorkflowDocument.ReleaseGatePath]);
            string? ReadText(string path) => snapshot.Entries.FirstOrDefault(entry => entry.Path == path) is { } entry
                ? StrictUtf8.GetString(entry.Bytes.AsSpan()) : null;
            return (ReadText(ToolsRelease.PinPath), ReadText(CiWorkflowDocument.ReleaseGatePath));
        }
        return AdmissionWorkflowTopology.HasRequiredBaseGate(workflow, defaultBranch, ReadReleasedGate)
            ? new AdmissionTopologyOutcome.SteadyStateActive(defaultBranch)
            : new AdmissionTopologyOutcome.BootstrapNotActive(defaultBranch);
    }

    public PreparedRepository Prepare(string? protectedBase) => Prepare(protectedBase, null);

    public PreparedRepository PrepareSourceOrScope(string revision, RawRepositorySnapshot current) =>
        Prepare(revision, current);

    public PreparedRepository PrepareDelta(string revision, RawRepositorySnapshot current) =>
        Prepare(revision, current, delta: true);

    private PreparedRepository Prepare(string? protectedBase, RawRepositorySnapshot? current, bool delta = false)
    {
        if (protectedBase is null || (IssuedGitInventory.Releases
            ? !IssuedGitInventory.History<bool>(new { op = "hex", text = protectedBase, digest = false })
            : protectedBase.Length != 40 || !protectedBase.All(char.IsAsciiHexDigit)))
            throw new InvalidOperationException("delta requires an explicit 40-hex base commit SHA");
        var revision = GitText("rev-parse", "--verify", $"{protectedBase}^{{commit}}").Trim();
        var matches = IssuedGitInventory.Releases
            ? IssuedGitInventory.History<bool>(new { op = "protected_commit", @base = protectedBase, resolved = revision })
            : string.Equals(revision, protectedBase, StringComparison.OrdinalIgnoreCase);
        if (!matches)
            throw new InvalidOperationException("base must name the commit itself");

        ImmutableArray<string> retired = default;
        ProtectedDeltaBaseline? deltaBaseline = null;
        var changes = ReadRawChanges(revision, out var gitChanges, current is null ? null : changes =>
        {
            if (!delta) return retired = ReadRetiredTools(revision, current);
            (retired, deltaBaseline) = ReadRetiredDelta(revision, current, changes);
            return retired;
        });
        return new PreparedRepository(revision, RawChangeSet.CreateWithKinds(changes), retired, deltaBaseline)
        {
            GitChangesBeforeReleaseExpansion = gitChanges,
            RetiredArchive = gitChanges is null ? null : RetiredArchiveDigest(revision),
        };
    }

    private string? RetiredArchiveDigest(string revision)
    {
        var previous = ReadSelectedRevision(revision, ["tools", ToolsRelease.PinPath],
            includeInventory: false, expandRelease: false);
        var pin = previous.Entries.SingleOrDefault(entry => entry.Path == ToolsRelease.PinPath);
        return pin is not null && !previous.Entries.Any(entry => ToolsRelease.IsTool(entry.Path))
            ? ToolsRelease.ReadDigest(pin.Bytes.AsMemory()) : null;
    }

    public IReadOnlySet<string>? ChangedPathsBetween(string fromCommit, string toCommit)
    {
        var diff = GitRaw(["diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", fromCommit, toCommit, "--"],
            allowNonzero: true);
        return diff.ExitCode == 0 ? ParseNulStrings(diff.StandardOutput).ToHashSet(StringComparer.Ordinal) : null;
    }

    public RawChangeSet ReadCurrentChanges()
    {
        var head = GitText("rev-parse", "HEAD").Trim();
        return ReadChanges(head);
    }

    // The working-tree delta for digestion and ledger readers. A copy source is reported by
    // git for provenance only: its working-tree bytes are unchanged, so it is not a change here.
    // Prepare keeps the raw record because admission consumers classify Copied themselves.
    public RawChangeSet ReadChanges(string revision) =>
        RawChangeSet.CreateWithKinds(ReadRawChanges(revision, out _)
            .Where(static change => change.Kind != RawChangeKind.Copied));

    private sealed record MergedChanges(Dictionary<string, RawChangeKind> Changes, HashSet<string> Retained);

    private MergedChanges ReadUntrackedChanges(string revision)
    {
        var status = ReadNameStatus(revision);
        if (IssuedGitInventory.Releases)
        {
            var changes = IssuedGitInventory.Status(status);
            var paths = ParseNulStrings(GitBytes("ls-files", "--others", "--exclude-standard", "-z"));
            return IssuedGitInventory.History<MergedChanges>(new { op = "untracked", changes, paths });
        }
        var tracked = ParseChanges(status)
            .GroupBy(static change => change.Path, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key,
                static group => group.MinBy(change => ChangeKindPriority(change.Kind)).Kind, StringComparer.Ordinal);
        var retained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in ParseNulStrings(GitBytes("ls-files", "--others", "--exclude-standard", "-z")))
        {
            if (!tracked.TryAdd(path, RawChangeKind.Added) && tracked[path] == RawChangeKind.Deleted)
                retained.Add(path);
        }
        return new(tracked, retained);
    }

    private (string Path, RawChangeKind Kind)[] ReadRawChanges(string revision, out RawChangeSet? gitChanges,
        Func<IReadOnlyDictionary<string, RawChangeKind>, ImmutableArray<string>>? readRetiredTools = null)
    {
        gitChanges = null;
        var (changes, retained) = ReadUntrackedChanges(revision);
        if (retained.Count > 0) ReconcileRetainedFiles(revision, retained, changes);
        if (changes.TryGetValue(ToolsRelease.PinPath, out var pinKind))
        {
            // Inspector can use verified installed sources for retired archive members.
            // An actual Git source change must survive the substitution below.
            if (pinKind == RawChangeKind.Deleted && readRetiredTools is not null)
                gitChanges = RawChangeSet.CreateWithKinds(changes.Where(static item => item.Value != RawChangeKind.Copied)
                    .Select(static item => (item.Key, item.Value)));
            var retired = readRetiredTools?.Invoke(changes) ?? default;
            if (IssuedGitInventory.Releases)
            {
                var release = retired.IsDefault ? ToolsRelease.Changes(root, revision)
                    .ToDictionary(change => change.Path, change => change.Kind, StringComparer.Ordinal) : null;
                changes = IssuedGitInventory.History<Dictionary<string, RawChangeKind>>(new
                {
                    op = "replace", changes, release, retired = retired.IsDefault ? null : retired.ToArray(),
                });
            }
            else
            {
                foreach (var path in changes.Keys.Where(ToolsRelease.IsTool).ToArray())
                    changes.Remove(path);
                var releaseChanges = retired.IsDefault ? ToolsRelease.Changes(root, revision)
                    : retired.Select(path => (path, RawChangeKind.Deleted));
                foreach (var (path, kind) in releaseChanges)
                    changes[path] = kind;
            }
        }
        return changes.OrderBy(static item => item.Key, StringComparer.Ordinal)
            .Select(static item => (item.Key, item.Value)).ToArray();
    }

    // An index deletion can have a nonignored working-tree file at the same path.
    // Compare the candidate snapshot's effective mode and raw bytes with the base tree.
    private void ReconcileRetainedFiles(string revision, HashSet<string> retained, Dictionary<string, RawChangeKind> changes)
    {
        var baseline = GitRepositoryTreeStream.Read(revision, (args, limit, input, read) => GitStreaming(args, limit, read, input))
            .Where(entry => retained.Contains(entry.Path)).ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        var current = ReadCurrent([.. retained.Select(path => ":(literal)" + path)]);
        var modes = current.PathInventory.ToDictionary(entry => entry.Path, entry => entry.EffectiveMode, StringComparer.Ordinal);
        foreach (var entry in current.Entries.Where(entry => retained.Contains(entry.Path)))
        {
            var original = baseline[entry.Path];
            var sha1 = original.ObjectId.Length == 40;
            var oid = FrozenContentAddress.ComputeGitBlobOid(entry.Bytes.AsSpan(), sha1 ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256);
            var mode = modes[entry.Path] == original.Mode;
            var body = oid == (sha1 ? "git-sha1:" : "git-sha256:") + original.ObjectId;
            var kind = IssuedGitInventory.Releases
                ? IssuedGitInventory.History<RawChangeKind?>(new { op = "change", before = true, after = true, mode, body })
                : mode && body ? (RawChangeKind?)null : RawChangeKind.Modified;
            if (kind is null)
                changes.Remove(entry.Path);
            else
                changes[entry.Path] = kind.Value;
        }
    }

    private byte[] ReadNameStatus(string revision)
    {
        var head = GitText("rev-parse", "HEAD").Trim();
        if (TrackedFilesMatch(head))
        {
            // Compare immutable trees outside the checkout so Git reads copy
            // candidates from its object store rather than reopening worktree files.
            var gitDirectory = GitText("rev-parse", "--absolute-git-dir").Trim();
            var changes = GitRaw(
                ["--git-dir=" + gitDirectory, "--bare", "diff-tree", "--no-commit-id", "-r",
                    "--name-status", "-z", "-M", "-C", "--find-copies-harder", revision, head, "--"],
                allowNonzero: false, workingDirectory: gitDirectory).StandardOutput;
            if (TrackedFilesMatch(head)) return changes;
        }
        return GitBytes("diff", "--name-status", "-z", "-M", "-C", "--find-copies-harder", revision, "--");
    }

    private bool TrackedFilesMatch(string revision)
    {
        string[][] probes =
        [
            ["diff", "--cached", "--quiet", "--no-ext-diff", "--no-textconv", revision, "--"],
            ["diff", "--quiet", "--no-ext-diff", "--no-textconv", revision, "--"],
        ];
        foreach (var arguments in probes)
        {
            var result = GitRaw(arguments, allowNonzero: true);
            var action = IssuedGitInventory.Releases
                ? IssuedGitInventory.History<int>(new { op = "comparison_probe", exit = result.ExitCode })
                : result.ExitCode;
            if (action == 1) return false;
            if (action != 0)
                throw InfrastructureFailure(GitCommandFailureKind.NonzeroExit, arguments,
                    exitCode: result.ExitCode, standardError: DecodeFailureText(result.StandardError));
        }
        return true;
    }

    private static int ChangeKindPriority(RawChangeKind kind) => kind switch
    {
        RawChangeKind.Deleted => 0,
        RawChangeKind.Added => 1,
        RawChangeKind.Modified => 2,
        RawChangeKind.Copied => 3,
        _ => throw new InvalidOperationException($"unsupported raw change kind: {kind}"),
    };

    public RawRepositorySnapshot ReadCurrent() => GitRepositorySnapshotReader.ReadCurrent(root);

    public RawRepositorySnapshot ReadCurrentProjection(Func<string, bool> readContents,
        Action<string, ReadOnlyMemory<byte>>? observeContentDigest = null) =>
        GitRepositorySnapshotReader.ReadCurrentProjection(root, readContents, observeContentDigest);

    public RawRepositorySnapshot ReadRevisionProjection(string revision, Func<string, bool> readContents,
        Action<string, ReadOnlyMemory<byte>>? observeContentDigest = null) =>
        ReadRevisionProjection(revision, readContents, observeContentDigest, expandRelease: true);

    private RawRepositorySnapshot ReadRevisionProjection(string revision, Func<string, bool> readContents,
        Action<string, ReadOnlyMemory<byte>>? observeContentDigest, bool expandRelease) =>
        GitRepositorySnapshotReader.ReadRevisionProjection(revision,
            (arguments, maximumErrorBytes, standardInput, readStandardOutput) =>
                GitStreaming(arguments, maximumErrorBytes, readStandardOutput, standardInput),
            (arguments, maximumErrorBytes, standardInput, readStandardOutput) =>
                GitStreaming(arguments, maximumErrorBytes, readStandardOutput, standardInput),
            readContents, observeContentDigest, expandRelease ? root : null);

    public RawRepositorySnapshot ReadCurrent(IReadOnlyList<string> paths) =>
        GitRepositorySnapshotReader.ReadCurrent(
            root,
            pathspecs:
            [
                .. paths,
                AdmissionPlanePolicy.FileMapPath,
                "Meta/FILEMAP.*.toml",
            ]);

    public RawRepositorySnapshot ReadRevision(string revision) =>
        ReadRevisionProjection(revision, static _ => true);

    private StreamedProcessOutput<T> GitStreaming<T>(IReadOnlyList<string> arguments, int maximumErrorBytes,
        Func<Stream, CancellationToken, Task<T>> readStandardOutput, ReadOnlyMemory<byte> standardInput)
    {
        try
        {
            var result = processRunner.RunStreaming(gitExecutable, arguments, root, gitTimeout,
                maximumErrorBytes, readStandardOutput, standardInput);
            if (result.ExitCode != 0)
                throw InfrastructureFailure(GitCommandFailureKind.NonzeroExit, arguments,
                    exitCode: result.ExitCode, standardError: DecodeFailureText(result.StandardError));
            return result;
        }
        catch (GitInfrastructureException) { throw; }
        catch (TimeoutException exception)
        {
            throw InfrastructureFailure(GitCommandFailureKind.Timeout, arguments, detail: exception.Message, exception: exception);
        }
        catch (Win32Exception exception)
        {
            throw InfrastructureFailure(exception.NativeErrorCode is 2 or 3
                ? GitCommandFailureKind.ExecutableNotFound : GitCommandFailureKind.Process,
                arguments, nativeErrorCode: exception.NativeErrorCode, detail: exception.Message, exception: exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw InfrastructureFailure(exception is InvalidOperationException
                ? GitCommandFailureKind.Process : GitCommandFailureKind.Io,
                arguments, detail: exception.Message, exception: exception);
        }
    }

    public RawRepositorySnapshot ReadRevision(string revision, IReadOnlyList<string> paths) =>
        ReadSelectedRevision(revision, paths, includeInventory: false);

    private RawRepositorySnapshot ReadSelectedRevision(string revision, IReadOnlyList<string> paths, bool includeInventory,
        bool expandRelease = true) =>
        GitRepositorySnapshotReader.ReadRevision(
            revision,
            (arguments, maximumOutputBytes, standardInput) => GitRaw(
                arguments,
                allowNonzero: false,
                maximumOutputBytes,
                standardInput),
            (arguments, maximumErrorBytes, standardInput, readStandardOutput) =>
                GitStreaming(arguments, maximumErrorBytes, readStandardOutput, standardInput),
            paths, expandRelease ? root : null, includeInventory);

    private string GitText(params string[] arguments) => StrictUtf8.GetString(GitBytes(arguments));

    private byte[] GitBytes(params string[] arguments)
    {
        var result = GitRaw(arguments, allowNonzero: false);
        return result.StandardOutput;
    }

    private ProcessOutput GitRaw(
        IEnumerable<string> arguments,
        bool allowNonzero,
        int maximumOutputBytes = DefaultGitOutputBytes,
        ReadOnlyMemory<byte> standardInput = default,
        string? workingDirectory = null)
    {
        var commandArguments = arguments.ToArray();
        ProcessOutput result;
        try
        {
            result = processRunner.Run(
                gitExecutable,
                commandArguments,
                workingDirectory ?? root,
                gitTimeout,
                maximumOutputBytes,
                standardInput);
        }
        catch (TimeoutException exception)
        {
            throw InfrastructureFailure(
                GitCommandFailureKind.Timeout,
                commandArguments,
                detail: exception.Message,
                exception: exception);
        }
        catch (Win32Exception exception)
        {
            throw InfrastructureFailure(
                exception.NativeErrorCode is 2 or 3
                    ? GitCommandFailureKind.ExecutableNotFound
                    : GitCommandFailureKind.Process,
                commandArguments,
                nativeErrorCode: exception.NativeErrorCode,
                detail: exception.Message,
                exception: exception);
        }
        catch (IOException exception)
        {
            throw InfrastructureFailure(
                GitCommandFailureKind.Io,
                commandArguments,
                detail: exception.Message,
                exception: exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw InfrastructureFailure(
                GitCommandFailureKind.Io,
                commandArguments,
                detail: exception.Message,
                exception: exception);
        }
        catch (InvalidOperationException exception)
        {
            throw InfrastructureFailure(
                GitCommandFailureKind.Process,
                commandArguments,
                detail: exception.Message,
                exception: exception);
        }

        if (!allowNonzero && result.ExitCode != 0)
        {
            throw InfrastructureFailure(
                GitCommandFailureKind.NonzeroExit,
                commandArguments,
                exitCode: result.ExitCode,
                standardError: DecodeFailureText(result.StandardError));
        }

        return result;
    }

    private GitInfrastructureException InfrastructureFailure(
        GitCommandFailureKind kind,
        IReadOnlyList<string> arguments,
        int? exitCode = null,
        int? nativeErrorCode = null,
        string standardError = "",
        string detail = "",
        Exception? exception = null) =>
        new(
            new GitCommandFailure(
                kind,
                gitExecutable,
                arguments.ToImmutableArray(),
                exitCode,
                nativeErrorCode,
                standardError,
                detail),
            exception);

    private static string DecodeFailureText(byte[] bytes) =>
        Encoding.UTF8.GetString(bytes).Trim();

    private static IEnumerable<string> ParseNulStrings(byte[] bytes) =>
        SplitNul(bytes).Select(static item => StrictUtf8.GetString(item));

    private static (string DefaultBranch, string Head) ParseRemoteDefaultHead(string output)
    {
        const string branchPrefix = "ref: refs/heads/";
        string? defaultBranch = null;
        string? defaultHead = null;
        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = rawLine.TrimEnd('\r').Split('\t');
            if (fields.Length != 2 || !string.Equals(fields[1], "HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            if (fields[0].StartsWith(branchPrefix, StringComparison.Ordinal))
            {
                defaultBranch = fields[0][branchPrefix.Length..];
            }
            else if (IsObjectId(fields[0]))
            {
                defaultHead = fields[0];
            }
        }

        if (string.IsNullOrEmpty(defaultBranch) || defaultHead is null)
        {
            throw new InvalidOperationException("origin HEAD did not identify one default branch and content address");
        }

        return (defaultBranch, defaultHead);
    }

    private static bool IsObjectId(string value) =>
        value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);

    private static IEnumerable<(string Path, RawChangeKind Kind)> ParseChanges(byte[] bytes)
    {
        var fields = SplitNul(bytes).Select(static item => StrictUtf8.GetString(item)).ToArray();
        for (var index = 0; index < fields.Length;)
        {
            var status = fields[index++];
            var pathCount = status.Length > 0 && status[0] is 'R' or 'C' ? 2 : 1;
            if (!ValidStatus(status) || index + pathCount > fields.Length)
            {
                throw new InvalidOperationException("git diff emitted invalid name-status metadata");
            }

            if (status[0] == 'R')
            {
                yield return (fields[index++], RawChangeKind.Deleted);
                yield return (fields[index++], RawChangeKind.Added);
                continue;
            }

            if (status[0] == 'C')
            {
                yield return (fields[index++], RawChangeKind.Copied);
                yield return (fields[index++], RawChangeKind.Added);
                continue;
            }

            var path = fields[index++];
            yield return (path, status[0] switch
            {
                'A' => RawChangeKind.Added,
                'D' => RawChangeKind.Deleted,
                _ => RawChangeKind.Modified,
            });
        }
    }

    private static bool ValidStatus(string status) => status switch
    {
        "A" or "M" or "D" or "T" or "U" or "X" or "B" => true,
        _ when status.Length > 1
            && status[0] is 'R' or 'C'
            && status.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0 => true,
        _ => false,
    };

    private static IEnumerable<byte[]> SplitNul(byte[] bytes)
    {
        var start = 0;
        for (var index = 0; index <= bytes.Length; index++)
        {
            if (index != bytes.Length && bytes[index] != 0) continue;
            if (index > start) yield return bytes[start..index];
            start = index + 1;
        }
    }

}
