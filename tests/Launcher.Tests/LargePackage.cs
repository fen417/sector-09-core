using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Sector09.Distribution;
using static Sector09.Contract;

namespace Sector09.Tests;

// Optional full-size, offline regression. Uses ~6 GiB of scratch space, no Unity data.
internal static class LargePackage
{
    public static async Task Run(string root)
    {
        var drive = new DriveInfo(Path.GetPathRoot(root)!);
        Require(drive.AvailableFreeSpace > (10L << 30), "The large test requires 10 GiB free.");
        using var process = Process.GetCurrentProcess();
        process.PriorityClass = ProcessPriorityClass.BelowNormal;
        const string version = "0.9.0";
        const long payloadBytes = (2L << 30) + 131072;
        string folder = Directory.CreateDirectory(Path.Combine(root, "large-parts")).FullName;
        string probe = Path.Combine(AppContext.BaseDirectory, "probe", "Sector09.PlayerProbe.exe");
        byte[] player = File.ReadAllBytes(probe);
        const string exeName = Fixture.Player;
        string data = Path.GetFileNameWithoutExtension(exeName) + "_Data/";
        var small = new Dictionary<string, byte[]> {
            [exeName] = player, ["UnityPlayer.dll"] = "OFFLINE FIXTURE"u8.ToArray(),
            [data + "globalgamemanagers"] = "OFFLINE"u8.ToArray(), [data + "boot.config"] = "fixture=1"u8.ToArray()
        };
        GameManifest manifest;
        using (var target = new SplitZipStream(folder, version, PartBytes))
        {
            using (var archive = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, bytes) in small)
                {
                    using var writer = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                    writer.Write(bytes);
                }
                var buffer = new byte[1024 * 1024];
                new Random(9).NextBytes(buffer);
                using var large = archive.CreateEntry(data + "test.resource", CompressionLevel.NoCompression).Open();
                for (long pos = 0; pos < payloadBytes; pos += buffer.Length)
                    large.Write(buffer, 0, (int)Math.Min(buffer.Length, payloadBytes - pos));
            }
            var (hash, parts) = target.Seal();
            manifest = Validate(new(1, "win-x64", version, exeName, Hex(SHA256.HashData(player)), target.Length,
                hash, payloadBytes + small.Values.Sum(b => (long)b.Length), small.Count + 1, parts));
        }
        File.WriteAllBytes(Path.Combine(folder, ManifestName), JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        var verified = Packager.Verify(folder);
        Require(verified.ArchiveBytes > (2L << 30) && verified.Parts.Length == 2 && verified.Parts[0].Bytes == PartBytes &&
                verified.Parts.All(p => p.Bytes < (2L << 30)), "Incorrect large split.");
        Console.WriteLine($"  archive {verified.ArchiveBytes} bytes, parts {string.Join(" + ", verified.Parts.Select(p => p.Bytes))}");
        using var feed = new GitHubFeed(new LocalFiles(folder, verified));
        var installer = new Installer(new StateStore(Path.Combine(root, "large-state")), feed);
        var game = await installer.InstallAsync(verified, Path.Combine(root, "large-install"), null, default);
        Require(new FileInfo(Path.Combine(game.Content, data, "test.resource")).Length == payloadBytes, "Incorrect size after reassembly.");
        await Installer.VerifyAsync(game, full: true, null, default);
        Console.WriteLine($"  extracted and hashed {payloadBytes} byte single file");
    }

    private sealed class LocalFiles(string folder, GameManifest manifest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            string name = manifest.Parts.Single(p => GitHubFeed.Url(manifest.Version, p.Name) == request.RequestUri?.AbsoluteUri).Name;
            Require(request.Method == HttpMethod.Get && request.Headers.Authorization == null, "Unexpected request.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StreamContent(File.OpenRead(Path.Combine(folder, name)))
            });
        }
    }
}
