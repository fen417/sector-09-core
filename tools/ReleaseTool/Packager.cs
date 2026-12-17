using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using static Sector09.Contract;

namespace Sector09.Distribution;

internal static class Packager
{
    private static readonly DateTimeOffset FixedTimestamp = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static GameManifest Pack(string source, string destination, string version)
    {
        string input = SafePath.LocalFolder(Path.GetFullPath(source));
        Parse(version);
        var files = Collect(input);
        foreach (var name in files) BuildPolicy.CheckPath(name);
        BuildPolicy.CheckExport(input, version);
        return WritePackage(input, destination, version, BuildPolicy.Player, files, PartBytes);
    }

    internal static string[] Collect(string input)
    {
        string[] names = SafePath.RegularFiles(input)
            .Select(p => Path.GetRelativePath(input, p).Replace('\\', '/'))
            .Order(StringComparer.Ordinal).ToArray();
        Require(names.Length is >= 4 and <= MaxFiles && names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length,
            "Unexpected file count or ambiguous file names.");
        foreach (var name in names) SafePath.Child(input, name);
        return names;
    }

    internal static GameManifest WritePackage(string input, string destination, string version, string player, string[] files, long limit)
    {
        Parse(version);
        GameArchive.CheckLayout(input, player);
        string output = SafePath.LocalFolder(Path.GetFullPath(destination));
        Require(!Directory.Exists(output) && !File.Exists(output) &&
            !output.StartsWith(Path.TrimEndingDirectorySeparator(input) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "Choose a new output folder outside the build.");
        string parent = Path.GetDirectoryName(output) ?? throw new InvalidDataException("Output must be a directory.");
        Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, ".pack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        string assets = Directory.CreateDirectory(Path.Combine(staging, "assets")).FullName;
        long total = 0;
        string? exeHash = null;
        var inventory = new List<Item>();
        var buffer = new byte[1024 * 1024 + 512];
        GameManifest result;
        using (var stream = new SplitZipStream(assets, version, limit))
        {
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (string relative in files)
                {
                    string file = SafePath.Child(input, relative);
                    SafePath.CheckLine(file);
                    using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 262144, FileOptions.SequentialScan);
                    total = checked(total + source.Length);
                    Require(total <= MaxInstallBytes, "Build is too large.");
                    var entry = archive.CreateEntry(relative, CompressionLevel.Fastest);
                    entry.LastWriteTime = FixedTimestamp;
                    entry.ExternalAttributes = 0;
                    using var destinationStream = entry.Open();
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    int n, carry = 0;
                    while ((n = source.Read(buffer, carry, buffer.Length - carry)) > 0)
                    {
                        BuildPolicy.Scan(buffer.AsSpan(0, carry + n), relative);
                        hash.AppendData(buffer, carry, n);
                        destinationStream.Write(buffer, carry, n);
                        int next = Math.Min(512, carry + n);
                        Buffer.BlockCopy(buffer, carry + n - next, buffer, 0, next);
                        carry = next;
                    }
                    string digest = Hex(hash.GetHashAndReset());
                    if (relative == player) exeHash = digest;
                    inventory.Add(new(relative, source.Length, digest));
                }
            }
            var (digestZip, parts) = stream.Seal();
            result = Validate(new(1, "win-x64", version, player, exeHash ?? "", stream.Length, digestZip, total, inventory.Count, parts));
        }
        File.WriteAllBytes(Path.Combine(assets, ManifestName), JsonSerializer.SerializeToUtf8Bytes(result, Json));
        File.WriteAllBytes(Path.Combine(staging, "inventory.local.json"), JsonSerializer.SerializeToUtf8Bytes(inventory, Json));
        Require(files.SequenceEqual(Collect(input)), "File list changed while packaging.");
        Verify(assets);
        Directory.Move(staging, output);
        return result;
    }

    public static GameManifest Verify(string directory)
    {
        string root = SafePath.LocalFolder(Path.GetFullPath(directory));
        string file = Path.Combine(root, ManifestName);
        SafePath.CheckLine(file);
        Require(new FileInfo(file).Length is > 0 and <= MaxJson, "Invalid manifest size.");
        var game = Read(File.ReadAllBytes(file));
        var expected = game.Parts.Select(p => p.Name).Append(ManifestName).Order(StringComparer.Ordinal);
        Require(Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(expected),
            "The release folder must contain only the manifest and the listed parts.");
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        foreach (var p in game.Parts)
        {
            string path = Path.Combine(root, p.Name);
            SafePath.CheckLine(path);
            using var input = File.OpenRead(path);
            Require(input.Length == p.Bytes, "Incorrect part length.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int n;
            while ((n = input.Read(buffer)) != 0)
            {
                whole.AppendData(buffer, 0, n);
                hash.AppendData(buffer, 0, n);
            }
            Require(SameHash(Hex(hash.GetHashAndReset()), p.Sha256), "Part SHA-256 mismatch.");
        }
        Require(SameHash(Hex(whole.GetHashAndReset()), game.ArchiveSha256), "Archive SHA-256 mismatch.");
        return game;
    }
}
