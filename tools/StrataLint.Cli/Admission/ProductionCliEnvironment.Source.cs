using System.Collections.Immutable;
using System.Runtime.InteropServices;
using StrataLint.Engine;

namespace StrataLint.Cli;

internal sealed partial class ProductionCliEnvironment
{
    private enum SourceStep : byte
    {
        ReadCurrent = 1, Prepare, ReadBaseline, CheckPlane, DecodeCurrent, LoadPolicy, Evaluate,
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SourceSequence(int count, uint current, uint protectedBase, [Out] byte[] steps, int capacity);

    private static readonly Lazy<SourceSequence> IssuedSequence = new(() =>
        Marshal.GetDelegateForFunctionPointer<SourceSequence>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_source_command_v1")));

    private static SourceStep[] SourceSteps(IReadOnlyList<string> arguments)
    {
        var count = arguments.Count;
        var current = count is 1 or 3 && arguments[0] == "--current";
        var protectedBase = current && count == 3 && arguments[1] == "--protected-base";
        if (!IssuedCoordinates.Enabled)
        {
            if (protectedBase)
                return [SourceStep.ReadCurrent, SourceStep.Prepare, SourceStep.ReadBaseline, SourceStep.CheckPlane,
                    SourceStep.DecodeCurrent, SourceStep.LoadPolicy, SourceStep.Evaluate];
            return current && count == 1
                ? [SourceStep.ReadCurrent, SourceStep.DecodeCurrent, SourceStep.LoadPolicy, SourceStep.Evaluate]
                : [];
        }

        var buffer = new byte[7];
        var used = IssuedSequence.Value(count, current ? 1u : 0u, protectedBase ? 1u : 0u, buffer, buffer.Length);
        if (used is not (0 or 4 or 7)) throw new InvalidDataException("invalid native source sequence");
        return buffer.Take(used).Select(static value => (SourceStep)value).ToArray();
    }

    public ExplicitCommandResult CheckSource(IReadOnlyList<string> arguments)
    {
        var timing = new AdmissionCheckTiming(timeProvider);
        ImmutableArray<Diagnostic> observations = [];
        try
        {
            var steps = SourceSteps(arguments);
            if (steps.Length == 0)
                throw new InvalidOperationException("USAGE: StrataLint check-source --current [--protected-base SHA]");
            RawRepositorySnapshot? raw = null, baselineRaw = null;
            PreparedRepository? prepared = null;
            RepositorySnapshot? current = null;
            ValidatedPolicy? policy = null;
            foreach (var step in steps)
            {
                switch (step)
                {
                    case SourceStep.ReadCurrent:
                        raw = timing.Measure("repository-read", () => AdmissionRepositoryInputs.ReadCurrent(repository));
                        break;
                    case SourceStep.Prepare:
                        prepared = repository.PrepareSourceOrScope(arguments[2], raw!);
                        break;
                    case SourceStep.ReadBaseline:
                        baselineRaw = repository.ReadSourceBaseline(prepared!);
                        break;
                    case SourceStep.CheckPlane:
                        var failure = EvaluateAdmissionPlane(raw!, baselineRaw!, prepared!.Changes, out observations);
                        if (failure is not null)
                            return new(2, RenderPlaneObservations(observations), failure.Message + "\n");
                        break;
                    case SourceStep.DecodeCurrent:
                        current = Decode(raw!);
                        break;
                    case SourceStep.LoadPolicy:
                        policy = RepositoryPolicyLoader.Load(current!) switch
                        {
                            PolicyLoadOutcome.Accepted accepted => accepted.Policy,
                            PolicyLoadOutcome.InfrastructureFailure error => throw new InvalidDataException(error.Message),
                        };
                        break;
                    case SourceStep.Evaluate:
                        return RenderStage(timing.Measure("source-prerequisite", () =>
                            RuleCatalog.Default.ExecuteSourcePrerequisite(current!, policy!,
                                baselineRaw is null ? null : Decode(baselineRaw), prepared?.Changes), Blocked),
                            observations, reportBlockingFindings: true);
                    default:
                        throw new InvalidDataException("unknown native source step");
                }
            }
            throw new InvalidDataException("incomplete native source sequence");
        }
        catch (Exception exception)
        {
            return new(2, RenderPlaneObservations(observations), "INFRASTRUCTURE_FAILURE " + exception.Message + "\n");
        }
    }
}
