using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace StrataLint.Cli;

internal static class HistoricalRegGitInventory
{
    // The original Git inventory only accepted a live Lake checkout. Its successor can
    // read the same immutable Git dependency directly from protected manifest bytes.
    internal const string Predecessor = "0.1.0-alpha.5.pr.123";
    internal const string Reader = "0.1.0-alpha.6.pr.240";

    internal static void Verify(string binary)
    {
        var expected = RuntimeInformation.RuntimeIdentifier switch
        {
            "linux-arm64" => "47ecd4d40c2a53b8be15454d4f56ffae0e5e7cd8b196b7bd9e23953cf7770c40",
            "linux-x64" => "ec0cebcf2b104d1cbc17fa4b0a40862ed01bd23858f4925a2ace4fb1d8d7d4a0",
            "osx-arm64" => "7bfc3819f05d41860c82ec1353ffd1e91aff13163ed3e622f8d1a81ef3be669c",
            _ => throw new InvalidDataException("unsupported platform for the historical Reg Git inventory"),
        };
        using var stream = File.OpenRead(binary);
        if (Convert.ToHexStringLower(SHA256.HashData(stream)) != expected)
            throw new InvalidDataException("historical Reg Git inventory differs from the issued executable");
    }
}
