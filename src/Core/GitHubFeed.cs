using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Sector09.Contract;

namespace Sector09;

public sealed class GitHubFeed : IGameFeed, IDisposable
{
    private const string Api = "https://api.github.com/repos/" + Repo + "/releases";
    private const string Base = "https://github.com/" + Repo + "/releases/download/";
    private readonly HttpClient client;
    private readonly record struct Asset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string Url,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest);
    private sealed record Entry(
        [property: JsonPropertyName("tag_name")] string Tag,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Pre,
        [property: JsonPropertyName("assets")] Asset[] Assets);
    private static readonly JsonSerializerOptions ApiJson = new() { MaxDepth = 32, AllowDuplicateProperties = false };

    public GitHubFeed() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxResponseHeadersLength = 64
    }) { }

    internal GitHubFeed(HttpMessageHandler handler)
    {
        client = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Sector09-Launcher/1.0");
    }

    public void Dispose() => client.Dispose();

    private static string? StableVersion(Entry? record)
    {
        if (record is not { Draft: false, Pre: false, PublishedAt: not null } ||
            record.Tag?.StartsWith(TagPrefix, StringComparison.Ordinal) != true) return null;
        string version = record.Tag[TagPrefix.Length..];
        return IsVersion(version) ? version : null;
    }

    private static News GetNews(Entry item)
    {
        string raw = item.Body ?? "";
        if (raw.Length > 10000) raw = raw[..9999] + "…";
        string body = new(raw.Where(c => c is '\n' or '\t' ||
            (!char.IsControl(c) && c is not (>= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))).ToArray());
        return new(item.Tag[TagPrefix.Length..], item.PublishedAt!.Value, body.Trim());
    }

    internal static string Url(string version, string name) => $"{Base}{TagPrefix}{version}/{name}";

    private static Asset CheckAsset(Entry r, string name, long maxSize)
    {
        var matches = r.Assets.Where(a => a.Name == name).ToArray();
        Require(matches.Length == 1, "В выпуске нет полного комплекта файлов.");
        var a = matches[0];
        Require(a.State == "uploaded" && a.Size > 0 && a.Size <= maxSize &&
            a.Url == Url(r.Tag[TagPrefix.Length..], name) &&
            a.Digest?.StartsWith("sha256:", StringComparison.Ordinal) == true && IsHash(a.Digest[7..]),
            "GitHub не подтвердил источник, размер или контрольную сумму файла.");
        return a;
    }

    public async Task<Release?> GetLatestAsync(CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        using var response = await OpenAsync(Api + "/latest", api: true, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureOk(response);
        var entry = JsonSerializer.Deserialize<Entry>(await ReadBoundedAsync(response, 4_194_304, timeout.Token), ApiJson);
        string? version = StableVersion(entry);
        Require(entry?.Assets != null && version != null, "Последний выпуск не является стабильной сборкой игры для Windows.");
        var manifest = CheckAsset(entry, ManifestName, MaxJson);
        using var file = await OpenAsync(manifest.Url, api: false, timeout.Token);
        EnsureOk(file);
        var bytes = await ReadBoundedAsync(file, (int)manifest.Size, timeout.Token);
        Require(bytes.LongLength == manifest.Size && SameHash(manifest.Digest![7..], Hex(SHA256.HashData(bytes))),
            "Контрольная сумма манифеста не совпала с GitHub.");
        var game = Read(bytes);
        Require(game.Version == version, "Версии релиза и манифеста различаются.");
        foreach (var part in game.Parts)
        {
            var asset = CheckAsset(entry, part.Name, PartBytes);
            Require(asset.Size == part.Bytes && SameHash(asset.Digest![7..], part.Sha256), "Часть архива отличается от опубликованной.");
        }

        var news = new List<News> { GetNews(entry) };
        using var extra = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        extra.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var history = await OpenAsync(Api + "?per_page=12", api: true, extra.Token);
            EnsureOk(history);
            var list = JsonSerializer.Deserialize<Entry[]>(await ReadBoundedAsync(history, 4_194_304, extra.Token), ApiJson);
            foreach (var item in list ?? [])
            {
                if (StableVersion(item) is { } old && Parse(old) < Parse(version) && news.All(n => n.Version != old))
                    news.Add(GetNews(item));
                if (news.Count == 6) break;
            }
        }
        catch (Exception e) when (!cancel.IsCancellationRequested &&
            e is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidDataException)
        {
            // Older release notes are optional. The current release has already passed all checks.
        }
        cancel.ThrowIfCancellationRequested();
        return new(game, news);
    }

    private async Task<HttpResponseMessage> OpenAsync(string url, bool api, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd(api ? "application/vnd.github+json" : "application/octet-stream");
        if (api) request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (api || response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect or HttpStatusCode.SeeOther))
            return response;
        var to = response.Headers.Location;
        response.Dispose();
        Require(to is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } && to.UserInfo.Length == 0 &&
            to.Host == "release-assets.githubusercontent.com" && string.IsNullOrEmpty(to.Fragment) &&
            to.AbsolutePath.StartsWith($"/github-production-release-asset/{RepoId}/", StringComparison.Ordinal),
            "Перенаправление за пределы хранилища этой игры запрещено.");
        using var cdn = new HttpRequestMessage(HttpMethod.Get, to);
        return await client.SendAsync(cdn, HttpCompletionOption.ResponseHeadersRead, cancel);
    }

    private static void EnsureOk(HttpResponseMessage msg)
    {
        if (msg.StatusCode == HttpStatusCode.OK) return;
        if (msg.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("GitHub временно ограничил запросы.", null, msg.StatusCode);
        if ((int)msg.StatusCode is >= 300 and < 400)
            throw new InvalidDataException("Неожиданное перенаправление при загрузке.");
        throw new HttpRequestException("Не удалось получить файл с GitHub.", null, msg.StatusCode);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage msg, int max, CancellationToken cancel)
    {
        Require(msg.Content.Headers.ContentLength is not long size || size <= max, "Ответ превышает допустимый размер.");
        await using var input = await msg.Content.ReadAsStreamAsync(cancel);
        using var output = new MemoryStream();
        var buffer = new byte[32768];
        int n;
        while ((n = await input.ReadAsync(buffer, cancel)) > 0)
        {
            Require(output.Length + n <= max, "Ответ превышает допустимый размер.");
            output.Write(buffer, 0, n);
        }
        return output.ToArray();
    }

    public async Task DownloadAsync(GameManifest game, Stream output, IProgress<Transfer>? progress, CancellationToken cancel)
    {
        Validate(game);
        long total = 0;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = ArrayPool<byte>.Shared.Rent(262144);
        try
        {
            foreach (var part in game.Parts)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(45));
                using var response = await OpenAsync(Url(game.Version, part.Name), api: false, idle.Token);
                EnsureOk(response);
                Require(response.Content.Headers.ContentLength is not long size || size == part.Bytes, "Неверный размер части архива.");
                await using var source = await response.Content.ReadAsStreamAsync(idle.Token);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long read = 0;
                while (true)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(45));
                    int n = await source.ReadAsync(buf.AsMemory(), idle.Token);
                    if (n == 0) break;
                    read += n;
                    Require(read <= part.Bytes, "Ответ сервера длиннее ожидаемого.");
                    hash.AppendData(buf, 0, n);
                    whole.AppendData(buf, 0, n);
                    await output.WriteAsync(buf.AsMemory(0, n), idle.Token);
                    total += n;
                    progress?.Report(new(Step.Download, total, game.ArchiveBytes));
                }
                Require(read == part.Bytes && SameHash(Hex(hash.GetHashAndReset()), part.Sha256),
                    "Проверка SHA-256 не пройдена. Загрузите игру ещё раз.");
            }
            Require(total == game.ArchiveBytes && SameHash(Hex(whole.GetHashAndReset()), game.ArchiveSha256),
                "Контрольная сумма архива не совпала.");
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}
