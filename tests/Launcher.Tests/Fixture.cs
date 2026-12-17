using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Sector09.Distribution;
using static Sector09.Contract;

namespace Sector09.Tests;

internal sealed record Fixture(GameManifest Manifest, string Directory, byte[][] Parts)
{
    public const string Player = "Sector09_Player.exe";
    public static Fixture Create(string root, string version, string suffix = "")
    {
        string dir = System.IO.Directory.CreateDirectory(Path.Combine(root, "fake-" + version + suffix)).FullName;
        foreach (string file in System.IO.Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "probe")))
        {
            if (file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
            string name = file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Player : Path.GetFileName(file);
            File.Copy(file, Path.Combine(dir, name));
        }
        string data = System.IO.Directory.CreateDirectory(Path.Combine(dir, "Sector09_Player_Data")).FullName;
        File.WriteAllText(Path.Combine(data, "globalgamemanagers"), "LOCAL TEST " + version);
        File.WriteAllText(Path.Combine(data, "boot.config"), "fixture=1\n");
        File.WriteAllText(Path.Combine(dir, "probe.fixture"), version);
        File.WriteAllText(Path.Combine(dir, "UnityPlayer.dll"), "LOCAL TEST ONLY");
        string outDir = Path.Combine(root, "bundle-" + version + suffix);
        string[] files = Packager.Collect(dir);
        var manifest = Packager.WritePackage(dir, outDir, version, Player, files, 24576);
        string assets = Path.Combine(outDir, "assets");
        return new(manifest, assets, manifest.Parts.Select(p => File.ReadAllBytes(Path.Combine(assets, p.Name))).ToArray());
    }

    public static Fixture Malformed(string name, int external = 0, bool duplicate = false)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (string entry in new[] { Player, "UnityPlayer.dll", "Sector09_Player_Data/boot.config", "Sector09_Player_Data/globalgamemanagers", name })
            {
                var e = zip.CreateEntry(entry);
                e.ExternalAttributes = entry == name ? external : 0;
                using var content = e.Open();
                content.WriteByte(1);
            }
            if (duplicate)
            {
                using var duplicateEntry = zip.CreateEntry(name.ToUpperInvariant()).Open();
                duplicateEntry.WriteByte(2);
            }
        }
        var data = bytes.ToArray();
        string hash = Hex(SHA256.HashData(data));
        int count = duplicate ? 6 : 5;
        var part = new AssetPart(PartName("9.0.0", 1), data.Length, hash);
        return new(new(1, "win-x64", "9.0.0", Player, hash, data.Length, hash, count, count, [part]), "", [data]);
    }
}

internal enum Failure { None, NoRelease, Offline, RateLimit, BadSize, WrongHost, WrongRepo, EvilRedirect,
    DowngradeRedirect, WrongDigest, BadPart, Truncated, Longer, BadTag, Preview, Draft, UnknownSchema, BadJson, BadHistory }

internal sealed class FakeGitHub(Fixture initial) : HttpMessageHandler
{
    public Fixture Build = initial;
    public Failure Failure;
    public int Requests, Downloads;
    public int? PauseAt;
    public bool Redirect;
    public TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Go = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpResponseMessage Ok(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    private static HttpResponseMessage JsonResponse(object dto) => Ok(JsonSerializer.SerializeToUtf8Bytes(dto));
    private object Asset(string name, byte[] data)
    {
        var url = GitHubFeed.Url(Build.Manifest.Version, name);
        if (Failure == Failure.WrongHost) url = url.Replace("github.com/", "github.com.invalid/");
        if (Failure == Failure.WrongRepo) url = url.Replace(Repo, "someone/sector-09-core");
        return new
        {
            name, browser_download_url = url, size = data.Length + (Failure == Failure.BadSize ? 1 : 0),
            state = "uploaded", digest = "sha256:" + (Failure == Failure.WrongDigest ? new string('1', 64) : Hex(SHA256.HashData(data)))
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        Requests++;
        if (request.Method != HttpMethod.Get || request.Headers.Authorization != null || request.RequestUri == null)
            throw new Exception("Unexpected network operation or credentials.");
        cancel.ThrowIfCancellationRequested();
        Uri uri = request.RequestUri;
        const string api = "https://api.github.com/repos/" + Repo + "/releases";
        string version = Build.Manifest.Version;
        byte[] json = Failure == Failure.BadJson ? "{"u8.ToArray() :
            JsonSerializer.SerializeToUtf8Bytes(Failure == Failure.UnknownSchema ? Build.Manifest with { Schema = 2 } : Build.Manifest, Json);
        if (uri.AbsoluteUri == api + "/latest")
        {
            if (Failure == Failure.NoRelease) return new(HttpStatusCode.NotFound);
            if (Failure == Failure.Offline) throw new HttpRequestException("Offline.");
            if (Failure == Failure.RateLimit) return new(HttpStatusCode.TooManyRequests);
            var assets = new List<object> { Asset(ManifestName, json) };
            for (int i = 0; i < Build.Parts.Length; ++i) assets.Add(Asset(Build.Manifest.Parts[i].Name, Build.Parts[i]));
            return JsonResponse(new
            {
                tag_name = TagPrefix + (Failure == Failure.BadTag ? "0.0.1" : version), draft = Failure == Failure.Draft,
                prerelease = Failure == Failure.Preview, published_at = "2026-12-17T05:20:00Z",
                body = "Локальная проверка установки и обновления.\nФайлы игры заменены тестовой программой.", assets
            });
        }
        if (uri.AbsoluteUri == api + "?per_page=12")
        {
            if (Failure == Failure.BadHistory) return new(HttpStatusCode.BadGateway);
            return JsonResponse(new[] {
                new { tag_name = "game-v0.7.0", draft = false, prerelease = false, published_at = "2026-12-14T05:20:00Z", body = "Проверка истории выпусков." },
                new { tag_name = "launcher-v1.0.0", draft = false, prerelease = true, published_at = "2026-12-12T05:20:00Z", body = "Hidden" }
            });
        }
        string name = Path.GetFileName(uri.AbsolutePath);
        string cdn = $"https://release-assets.githubusercontent.com/github-production-release-asset/{RepoId}/{name}";
        if (uri.AbsoluteUri == GitHubFeed.Url(version, name))
        {
            if (Redirect || Failure is Failure.EvilRedirect or Failure.DowngradeRedirect)
            {
                var result = new HttpResponseMessage(HttpStatusCode.Redirect);
                result.Headers.Location = new Uri(Failure switch
                {
                    Failure.EvilRedirect => cdn.Replace(RepoId.ToString(), "123456"),
                    Failure.DowngradeRedirect => cdn.Replace("https:", "http:"),
                    _ => cdn
                });
                return result;
            }
        }
        else if (uri.AbsoluteUri != cdn || !Redirect) throw new Exception("Request to an unexpected repository, host or API.");
        if (name == ManifestName) return Ok(json);
        int index = Array.FindIndex(Build.Manifest.Parts, p => p.Name == name);
        if (index < 0) throw new Exception("Unlisted request.");
        Downloads++;
        if (PauseAt == index)
        {
            Paused.TrySetResult();
            await Go.Task.WaitAsync(cancel);
        }
        byte[] bytes = Build.Parts[index].ToArray();
        if (Failure == Failure.BadPart) bytes[0] ^= 0x1;
        if (Failure == Failure.Truncated) return Ok(bytes[..^1]);
        if (Failure == Failure.Longer) return Ok([.. bytes, 1]);
        return Ok(bytes);
    }
}
