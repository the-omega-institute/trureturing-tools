using System.Text;
using System.Text.Json;
using StrataLint.Cli;
using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.CliIntegration.Tests;

public sealed class InstalledScribeProjectionTests
{
    private const string Pointer = "Meta/ReportProducers/scribe-content.json";

    private static RepositorySnapshot Snapshot(params RawRepositoryEntry[] entries) =>
        Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(RawRepositorySnapshot.Create(entries))).Snapshot;

    [Theory]
    [InlineData("true\n", true)]
    [InlineData("false\r\n", false)]
    public void SendsTheActualRegistrationAndChangedPaths(string answer, bool expected)
    {
        var snapshot = Snapshot(RawRepositoryEntry.FromText(Pointer, "original\n"),
            RawRepositoryEntry.FromText("README.md", "not a registration"));
        var result = InstalledScribeProjection.Read(snapshot, RawChangeSet.Create(["deleted.txt"]), (arguments, bytes) =>
        {
            Assert.Equal(["lean-inputs", "--projection-affected", "--snapshot-from", "-"], arguments);
            using var document = JsonDocument.Parse(bytes);
            var files = document.RootElement.GetProperty("files");
            Assert.Equal("original\n", Encoding.UTF8.GetString(files.GetProperty(Pointer).GetBytesFromBase64()));
            Assert.Equal(JsonValueKind.Null, files.GetProperty("README.md").ValueKind);
            Assert.Equal("deleted.txt", document.RootElement.GetProperty("changes")[0].GetString());
            return new ProcessOutput(0, Encoding.UTF8.GetBytes(answer), []);
        });
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(0, "false\ntrue\n", "", "Invalid Scribe projection response.")]
    [InlineData(2, "", "invalid producer registration\n", "invalid producer registration")]
    [InlineData(7, "", "", "Scribe projection exited 7.")]
    public void ARefusalOrMalformedAnswerCannotBecomeAnUnaffectedProjection(int code, string stdout, string stderr, string expected)
    {
        var error = Assert.Throws<InvalidDataException>(() => InstalledScribeProjection.Read(Snapshot(),
            RawChangeSet.Create([]), (_, _) => new ProcessOutput(code, Encoding.UTF8.GetBytes(stdout), Encoding.UTF8.GetBytes(stderr))));
        Assert.Equal(expected, error.Message);
    }

    [Fact]
    public void CannotSubstituteAnEmptyRegistrationForAnUnreadSnapshotEntry()
    {
        var snapshot = Snapshot(new RawRepositoryEntry(Pointer, [], ContentWasRead: false));
        var error = Assert.Throws<InvalidDataException>(() => InstalledScribeProjection.Read(snapshot,
            RawChangeSet.Create([]), (_, _) => throw new InvalidOperationException("Unexpected invocation")));
        Assert.Contains(Pointer, error.Message);
    }
}
