using System.Buffers;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using static Sector09.Contract;

namespace Sector09;

public sealed record Item(string Path, long Bytes, string Sha256);

public static class GameArchive
{
    public static void CheckX64(string exe)
    {
        using var input = File.OpenRead(exe);
        using var reader = new PEReader(input);
        var header = reader.PEHeaders;
        Require(header.CoffHeader.Machine == Machine.Amd64 &&
                header.PEHeader?.Magic == PEMagic.PE32Plus && header.CoffHeader.Characteristics.HasFlag(Characteristics.ExecutableImage) &&
                !header.CoffHeader.Characteristics.HasFlag(Characteristics.Dll), "Нужна игра для 64-разрядной Windows.");
    }

    public static void CheckLayout(string root, string exe)
    {
        CheckExe(exe);
        string data = Path.GetFileNameWithoutExtension(exe) + "_Data/";
        foreach (string name in new[] { exe, "UnityPlayer.dll", data + "globalgamemanagers", data + "boot.config" })
        {
            string file = SafePath.Child(root, name);
            SafePath.CheckLine(file);
            Require(File.Exists(file) && new FileInfo(file).Length > 0, "В сборке не хватает файлов Unity.");
        }
        CheckX64(SafePath.Child(root, exe));
    }

    // Only files, written with forward slashes by ReleaseTool. Directory entries, links,
    // DOS device paths, aliases and ambiguous NTFS names are never necessary.
    public static async Task<Item[]> ExtractAsync(Stream source, string root, GameManifest game,
        IProgress<Transfer>? progress, CancellationToken cancel)
    {
        Validate(game);
        Require(source.CanSeek && source.Length == game.ArchiveBytes, "Архив загружен не полностью.");
        SafePath.CheckLine(root);
        Require(!Directory.Exists(root) && !File.Exists(root), "Временная папка уже существует.");
        using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        Require(zip.Entries.Count == game.FileCount, "Не совпадает количество файлов в архиве.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var e in zip.Entries)
        {
            cancel.ThrowIfCancellationRequested();
            int mode = (e.ExternalAttributes >> 16) & 0xf000;
            Require(mode is 0 or 0x8000 &&
                ((FileAttributes)e.ExternalAttributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0 &&
                !e.IsEncrypted, "В архиве есть ссылка, специальный или зашифрованный файл.");
            string dest = SafePath.Child(root, e.FullName);
            Require(paths.Add(dest) && !folders.Contains(dest), "В архиве повторяется путь к файлу.");
            for (string? parent = Path.GetDirectoryName(dest);
                 parent != null && !parent.Equals(root, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent))
            {
                Require(!paths.Contains(parent), "Имена файла и папки совпадают.");
                if (!folders.Add(parent)) break;
            }
            Require(e.Length >= 0 && e.Length <= game.InstalledBytes - total, "Размер распаковки превышает заявленный.");
            total += e.Length;
        }
        Require(total == game.InstalledBytes && paths.Contains(SafePath.Child(root, game.Exe)), "Состав архива не совпадает с манифестом.");

        Directory.CreateDirectory(root);
        var items = new List<Item>(game.FileCount);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(262144);
        long written = 0;
        try
        {
            foreach (var e in zip.Entries)
            {
                cancel.ThrowIfCancellationRequested();
                string dest = SafePath.Child(root, e.FullName);
                SafePath.CheckLine(dest);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var file = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var entry = await e.OpenAsync(cancel);
                long length = 0;
                int n;
                while ((n = await entry.ReadAsync(buffer, cancel)) != 0)
                {
                    length += n;
                    Require(length <= e.Length, "Файл превышает допустимый размер.");
                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), cancel);
                    written += n;
                    progress?.Report(new(Step.Extract, written, total));
                }
                Require(length == e.Length, "Файл распакован не полностью.");
                string digest = Hex(hash.GetHashAndReset());
                if (e.FullName.Equals(game.Exe, StringComparison.OrdinalIgnoreCase))
                    Require(SameHash(digest, game.ExeSha256), "Контрольная сумма файла запуска не совпала.");
                items.Add(new(e.FullName, length, digest));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        CheckLayout(root, game.Exe);
        return items.ToArray();
    }
}
