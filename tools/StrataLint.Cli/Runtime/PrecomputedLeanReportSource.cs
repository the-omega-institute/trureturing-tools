using StrataLint.Runtime;
using StrataLint.Engine;
using System.Text;
using System.Text.Json;

namespace StrataLint.Cli;

internal sealed class PrecomputedLeanReportSource(string repositoryRoot) : ILeanReportSource
{
    internal static TimeSpan VerificationBudget(long reportBytes)
    {
        // The installed verifier processed the 237 MiB scoped report in 421 seconds on Linux ARM64.
        const double bytesPerSecond = 384 * 1024;
        return TimeSpan.FromSeconds(Math.Clamp(reportBytes / bytesPerSecond,
            BoundedProcessRunner.HangDetectionBudget.TotalSeconds, TimeSpan.FromMinutes(10).TotalSeconds));
    }

    private readonly string reportPath = LeanCompiledArtifactReports.ResolveReportPath(repositoryRoot);

    public LeanAxiomReport Load(LeanReportScope scope) =>
        RawLeanReportArtifact.ReadFileForScope(reportPath, scope, validateMaterials: true);

    internal CapturedBundle Capture() => new(repositoryRoot, reportPath);

    internal sealed class CapturedBundle(string repositoryRoot, string sourcePath) : ILeanReportSource, IDisposable
    {
        private static readonly string[] Suffixes = ["", ".sha256", ".input.attestation", ".provenance.json", ".materials.zip"];
        private readonly string directory = Path.Combine(Path.GetTempPath(), "stratalint-report-consumer-" + Guid.NewGuid().ToString("N"));
        private string ReportPath => Path.Combine(directory, Path.GetFileName(sourcePath));
        private string? targets;

        public LeanAxiomReport Load(LeanReportScope scope)
        {
            CaptureFiles();
            targets = string.Join(' ', scope.Targets.Select(static path => path.Value[..^5].Replace('/', '.')));
            return RawLeanReportArtifact.ReadFileForScope(ReportPath, scope, validateMaterials: true);
        }

        internal JsonDocument CaptureProvenance()
        {
            CaptureFiles();
            using var stream = File.OpenRead(ReportPath + ".provenance.json");
            return JsonDocument.Parse(stream);
        }

        private void CaptureFiles()
        {
            if (Directory.Exists(directory)) return;
            Directory.CreateDirectory(directory);
            // Keep the report and its lazy statement materials alive for the entire batch.
            // Missing companions retain the final emission's failure-after-commit behavior.
            foreach (var suffix in Suffixes)
                if (File.Exists(sourcePath + suffix))
                    File.Copy(sourcePath + suffix, ReportPath + suffix);
        }

        internal void ValidateForEmission(string? reportWorkspace = null)
        {
            if (string.IsNullOrWhiteSpace(targets))
                throw new InvalidOperationException("captured report has no explicit Lean target scope");
            foreach (var suffix in Suffixes)
                if (!File.Exists(ReportPath + suffix))
                    throw new InvalidOperationException("raw Lean report bundle is incomplete at " + sourcePath + suffix);
            string[] arguments = string.IsNullOrEmpty(reportWorkspace)
                ? [Path.Combine(repositoryRoot, "tools/scripts/report/lean-report-input.sh"), "verify-scoped",
                    "--repository", repositoryRoot, "--report", ReportPath, "--targets", targets]
                : ["--host-root", repositoryRoot, "verify-scoped", ReportPath, targets];
            var verification = BoundedProcessRunner.Run(string.IsNullOrEmpty(reportWorkspace) ? "/bin/bash" : reportWorkspace,
                arguments, repositoryRoot, VerificationBudget(new FileInfo(ReportPath).Length), 64 * 1024 * 1024);
            if (verification.ExitCode != 0)
                throw new InvalidOperationException(Encoding.UTF8.GetString(verification.StandardError).Trim());
        }

        public void Dispose()
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
