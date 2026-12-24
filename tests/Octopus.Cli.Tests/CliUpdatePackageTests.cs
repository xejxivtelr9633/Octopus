using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Octopus.Cli.Commands;
using Octopus.Updates;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class CliUpdatePackageTests
{
    [Theory]
    [InlineData("Octopus-Cli-9.9.9-win-x64.zip", "octopus.exe")]
    [InlineData("Octopus-Cli-9.9.9-linux-x64.tar.gz", "octopus")]
    public async Task Downloaded_package_is_unpacked(string packageName, string exeName)
    {
        var ct = TestContext.Current.CancellationToken;
        var package = Pack(packageName, exeName, "new binary");
        var tempDir = Directory.CreateTempSubdirectory("octopus-cli-update-test-").FullName;
        try
        {
            using var http = new HttpClient(new PackageHttp(package));
            var asset = new UpdateAsset
            {
                Name = packageName,
                Url = "https://example.test/" + packageName,
                Size = package.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(package)),
            };
            var verified = false;

            var extracted = await MaintenanceCommands.DownloadAndExtractAsync(new UpdateDownloader(http), asset, tempDir, () => verified = true, ct);

            Assert.True(verified);
            Assert.Equal("new binary", await File.ReadAllTextAsync(Path.Combine(extracted, exeName), ct));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static byte[] Pack(string packageName, string entryName, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        using var buffer = new MemoryStream();
        if (packageName.EndsWith(".zip", StringComparison.Ordinal))
        {
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = zip.CreateEntry(entryName).Open();
                entry.Write(bytes);
            }
        }
        else
        {
            using var gzip = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true);
            using var tar = new TarWriter(gzip);
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entryName) { DataStream = new MemoryStream(bytes) });
        }

        return buffer.ToArray();
    }

    private sealed class PackageHttp(byte[] package) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(package) });
    }
}
