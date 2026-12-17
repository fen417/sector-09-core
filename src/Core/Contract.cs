using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Sector09;

public sealed record AssetPart(string Name, long Bytes, string Sha256);
public sealed record GameManifest(
    int Schema, string Platform, string Version, string Exe, string ExeSha256,
    long ArchiveBytes, string ArchiveSha256, long InstalledBytes, int FileCount, AssetPart[] Parts);

public sealed record News(string Version, DateTimeOffset PublishedAt, string Body);
public sealed record Release(GameManifest Game, IReadOnlyList<News> News);
public enum Step { Download, Extract, Check, Activate }
public sealed record Transfer(Step Stage, long Done, long Total);
public interface IGameFeed
{
    Task<Release?> GetLatestAsync(CancellationToken cancel);
    Task DownloadAsync(GameManifest game, Stream output, IProgress<Transfer>? progress, CancellationToken cancel);
}

public static partial class Contract
{
    public const string Repo = "fen417/sector-09-core";
    public const long RepoId = 1500320947;
    public const string ManifestName = "sector09-win-x64.json";
    public const string TagPrefix = "game-v";
    public const long PartBytes = 1_800_000_000;
    public const long MaxArchiveBytes = 256L << 30;
    public const long MaxInstallBytes = 512L << 30;
    public const int MaxFiles = 100_000;
    public const int MaxJson = 256 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, MaxDepth = 16,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    [GeneratedRegex(@"\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Stable();
    [GeneratedRegex(@"\A[A-Za-z0-9][ A-Za-z0-9_-]{0,59}\.exe\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SimpleExe();
    public static void Require([DoesNotReturnIf(false)] bool valid, string reason)
    {
        if (!valid) throw new InvalidDataException(reason);
    }

    public static bool IsVersion([NotNullWhen(true)] string? version) => version is not null && Stable().IsMatch(version);
    public static Version Parse(string version)
    {
        Require(IsVersion(version), "Нужна версия в формате X.Y.Z.");
        return Version.Parse(version);
    }
    public static bool IsHash([NotNullWhen(true)] string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    public static bool SameHash(string? a, string? b) => IsHash(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    public static string Hex(byte[] hash) => Convert.ToHexStringLower(hash);
    public static string PartName(string version, int index) => FormattableString.Invariant($"sector09-{version}-win-x64.zip.part{index:D3}");
    public static void CheckExe(string exe)
    {
        Require(!string.IsNullOrEmpty(exe) && SimpleExe().IsMatch(exe) && !exe.Contains("CrashHandler", StringComparison.OrdinalIgnoreCase),
            "В манифесте указан недопустимый файл игры.");
        SafePath.Segment(exe);
    }

    public static GameManifest Validate(GameManifest m)
    {
        Require(m.Schema == 1 && m.Platform == "win-x64", "Эта сборка несовместима с лаунчером.");
        Parse(m.Version);
        CheckExe(m.Exe);
        Require(IsHash(m.ExeSha256) && IsHash(m.ArchiveSha256), "Отсутствует контрольная сумма игры.");
        Require(m.ArchiveBytes is > 0 and <= MaxArchiveBytes && m.InstalledBytes is > 0 and <= MaxInstallBytes &&
                m.FileCount is >= 4 and <= MaxFiles, "Неверный размер сборки.");
        Require(m.Parts is { Length: > 0 and <= 900 }, "Нет корректного списка частей архива.");
        long sum = 0;
        for (int i = 0; i < m.Parts.Length; ++i)
        {
            var part = m.Parts[i];
            Require(part != null && part.Name == PartName(m.Version, i + 1) &&
                    part.Bytes is > 0 and <= PartBytes && IsHash(part.Sha256), "Недопустимая часть архива.");
            sum = checked(sum + part.Bytes);
        }
        Require(sum == m.ArchiveBytes, "Размер архива не совпадает с суммой частей.");
        return m;
    }

    public static GameManifest Read(ReadOnlySpan<byte> bytes)
    {
        Require(bytes.Length is > 0 and <= MaxJson, "Неверный размер манифеста.");
        return Validate(JsonSerializer.Deserialize<GameManifest>(bytes, Json) ?? throw new InvalidDataException("Пустой манифест."));
    }

    public static async Task<string> HashFileAsync(string path, CancellationToken cancel = default)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Hex(await SHA256.HashDataAsync(input, cancel));
    }
}
