using System.Runtime.InteropServices;

namespace StrataLint.Engine;

internal static partial class RepositoryPathPolicy
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate uint RegPath(string value, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint RegStep(uint kind, uint owner, uint domain);

    private static readonly Lazy<(RegPath Classify, RegStep Next)> InstalledReg = new(() =>
    {
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return (Marshal.GetDelegateForFunctionPointer<RegPath>(
            NativeLibrary.GetExport(library, "trureturing_reg_path_v1")),
            Marshal.GetDelegateForFunctionPointer<RegStep>(
                NativeLibrary.GetExport(library, "trureturing_reg_step_v1")));
    });

    private static bool IsIssuedDeclaration(string value, ValidatedPolicy policy)
    {
        var (classify, next) = InstalledReg.Value;
        var kind = classify(value, value.Length);
        RepoPath? suffix = null;
        uint owner = 0, domain = 0;
        while (true)
        {
            switch (next(kind, owner, domain))
            {
                case 0: return false;
                case 1: return true;
                case 2 when owner == 0:
                    suffix = RepoPath.CreateKnown(value["Reg/".Length..]);
                    owner = Validate(suffix, policy) is null ? 2u : 1u;
                    break;
                case 3 when suffix is not null && owner == 2 && domain == 0:
                    domain = HasControlledDomain(suffix, policy) ? 2u : 1u;
                    break;
                default: throw new InvalidDataException("invalid native Reg declaration decision");
            }
        }
    }

    private static bool IsDeclarationSourcePath(string value, ValidatedPolicy policy)
    {
        if (IssuedCoordinates.Enabled) return IsIssuedDeclaration(value, policy);

        if (!value.EndsWith(".lean", StringComparison.Ordinal)) return false;
        if (value.StartsWith("Reg/D5/", StringComparison.Ordinal))
        {
            var suffix = RepoPath.CreateKnown(value["Reg/".Length..]);
            if (!TryResolve(suffix, out var gid) || gid?.ToTarget() is not Target.Formal
                || Validate(suffix, policy) is not null) return false;
            // Formal GID grammar checks strata and segment shape; SL-011's existing
            // controlled-domain relation also applies to a declaration owner suffix.
            var parts = suffix.Value.Split('/');
            return parts[1].StartsWith("X_", StringComparison.Ordinal)
                || HasControlledDomain(suffix, policy);
        }

        if (!value.StartsWith("Reg/Support/", StringComparison.Ordinal)
            && !value.StartsWith("Reg/Catalogs/", StringComparison.Ordinal)) return false;
        var segments = value[..^5].Split('/');
        return segments.Length >= 3 && segments.Skip(2).All(CamelPattern.IsMatch);
    }
}
