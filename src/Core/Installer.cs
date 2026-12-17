using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using static Sector09.Contract;

namespace Sector09;

public sealed class Installer(StateStore store, IGameFeed feed)
{
    private const long Margin = 96L << 20;
    public static long RequiredBytes(GameManifest game) => checked(game.ArchiveBytes + game.InstalledBytes + Margin);
    internal Action? BeforeCommit { get; init; }

    public async Task<Installed> InstallAsync(GameManifest game, string root, IProgress<Transfer>? progress, CancellationToken cancel)
    {
        Validate(game);
        root = SafePath.LocalFolder(root);
        using var gate = store.Lock();
        var old = store.Load();
        if (old.Current is { } existing)
        {
            Require(Parse(game.Version) >= Parse(existing.Version), "Этот выпуск старше установленной игры.");
            if (game.Version == existing.Version)
                Require(SameHash(game.ExeSha256, existing.ExeSha256), "Изменённый выпуск должен иметь новый номер версии.");
        }

        cancel.ThrowIfCancellationRequested();
        Require(new DriveInfo(root[..3]).AvailableFreeSpace >= RequiredBytes(game), "Недостаточно свободного места на диске.");
        string library = Path.Combine(root, "Sector09.files");
        SafePath.CheckLine(library);
        Directory.CreateDirectory(library);
        string id = Guid.NewGuid().ToString("N");
        string temp = Path.Combine(library, ".partial-" + id);
        Require(!Directory.Exists(temp) && !File.Exists(temp), "Временная папка занята.");
        Directory.CreateDirectory(temp);
        string pending = temp;
        bool committed = false;
        try
        {
            string zip = Path.Combine(temp, "package.zip");
            string content = Path.Combine(temp, "game");
            Item[] items;
            await using (var archive = new FileStream(zip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                262144, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                progress?.Report(new(Step.Download, 0, game.ArchiveBytes));
                await feed.DownloadAsync(game, archive, progress, cancel);
                await archive.FlushAsync(cancel);
                cancel.ThrowIfCancellationRequested();
                Require(archive.Length == game.ArchiveBytes, "Не все части архива были загружены.");
                archive.Position = 0;
                progress?.Report(new(Step.Extract, 0, game.InstalledBytes));
                items = await GameArchive.ExtractAsync(archive, content, game, progress, cancel);
            }
            File.Delete(zip);
            string index = Path.Combine(temp, "inventory.json");
            await using (var output = new FileStream(index, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                await JsonSerializer.SerializeAsync(output, items, Json, cancel);
                output.Flush(flushToDisk: true);
            }
            var next = new Installed(root, game.Version, id, game.Exe, game.ExeSha256, await HashFileAsync(index, cancel));
            SafePath.CheckLine(next.Folder);
            cancel.ThrowIfCancellationRequested();
            Directory.Move(temp, next.Folder);
            pending = next.Folder;
            await VerifyAsync(next, full: false, progress, cancel);
            cancel.ThrowIfCancellationRequested();
            progress?.Report(new(Step.Activate, 1, 1));
            BeforeCommit?.Invoke();
            cancel.ThrowIfCancellationRequested();
            // The only commit point. Nothing is replaced inside any existing game directory.
            var previous = old.Current?.IsPresent() == true && old.Current.Version != game.Version ? old.Current : old.Previous;
            store.Save(new(next, previous));
            committed = true;
            return next;
        }
        finally
        {
            if (!committed) DiscardStaging(library, pending, id, game.Version);
        }
    }

    private static void DiscardStaging(string library, string pending, string id, string version)
    {
        try
        {
            if (!Guid.TryParseExact(id, "N", out _) ||
                (pending != Path.Combine(library, ".partial-" + id) && pending != Path.Combine(library, $"v{version}-{id}"))) return;
            SafePath.CheckLine(pending);
            if (!Directory.Exists(pending)) return;
            // Never follow a junction during cleanup. Leave suspicious work directories untouched.
            foreach (string _ in SafePath.RegularFiles(pending)) { }
            Directory.Delete(pending, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { /* The old version remains in place even if the OS holds a file handle. */ }
    }

    private static bool ExecutableCode(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".exe" or ".dll" or ".winmd" or ".asi" or ".com" or ".bat" or ".cmd" or ".ps1" or ".scr" or ".js" or ".vbs" or ".sys" or ".cpl";

    public static async Task VerifyAsync(Installed game, bool full, IProgress<Transfer>? progress, CancellationToken cancel)
    {
        Require(game.IsPresent(), "Файлы игры не найдены. Подключите диск или восстановите игру.");
        GameArchive.CheckLayout(game.Content, game.Exe);
        string catalog = Path.Combine(game.Folder, "inventory.json");
        Require(new FileInfo(catalog).Length is > 0 and <= 256 * 1024 * 1024, "Не удалось проверить список файлов.");
        byte[] bytes = await File.ReadAllBytesAsync(catalog, cancel);
        Require(SameHash(Hex(SHA256.HashData(bytes)), game.InventorySha256), "Список файлов игры изменён.");
        var entries = JsonSerializer.Deserialize<Item[]>(bytes, Json);
        Require(entries is { Length: >= 4 and <= MaxFiles }, "Список файлов игры повреждён.");
        var indexed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new List<(string File, Item Metadata)>();
        long total = 0;
        bool foundExe = false;
        foreach (var item in entries)
        {
            cancel.ThrowIfCancellationRequested();
            Require(item != null && IsHash(item.Sha256) && item.Bytes is >= 0 and <= MaxInstallBytes, "Повреждена запись файла.");
            string file = SafePath.Child(game.Content, item.Path);
            Require(indexed.Add(file), "В списке есть повторяющиеся файлы.");
            if (file.Equals(game.Executable, StringComparison.OrdinalIgnoreCase))
            {
                Require(SameHash(game.ExeSha256, item.Sha256), "Изменён файл запуска игры.");
                foundExe = true;
            }
            SafePath.CheckLine(file);
            Require(File.Exists(file) && new FileInfo(file).Length == item.Bytes, "Файлы игры повреждены. Выполните восстановление.");
            if (full || ExecutableCode(file))
            {
                total = checked(total + item.Bytes);
                queue.Add((file, item));
            }
        }
        Require(foundExe, "Файл запуска отсутствует в списке.");
        foreach (var file in SafePath.RegularFiles(game.Content))
        {
            cancel.ThrowIfCancellationRequested();
            Require(!ExecutableCode(file) || indexed.Contains(file), "В папке игры обнаружен дополнительный исполняемый файл.");
        }
        long read = 0;
        progress?.Report(new(Step.Check, 0, total));
        foreach (var (file, item) in queue)
        {
            Require(SameHash(await HashFileAsync(file, cancel), item.Sha256), "Контрольная сумма файла игры не совпала. Восстановите игру.");
            read += item.Bytes;
            progress?.Report(new(Step.Check, read, total));
        }
    }

    public async Task<Installed> RollbackAsync(IProgress<Transfer>? progress, CancellationToken cancel)
    {
        using var gate = store.Lock();
        var state = store.Load();
        Require(state.Previous != null, "Предыдущая версия недоступна.");
        await VerifyAsync(state.Previous, full: true, progress, cancel);
        cancel.ThrowIfCancellationRequested();
        store.Save(new(state.Previous, state.Current));
        return state.Previous;
    }

    public async Task<Process> PlayAsync(IProgress<Transfer>? progress, CancellationToken cancel)
    {
        using var gate = store.Lock();
        var game = store.Load().Current;
        Require(game != null, "Сначала установите игру.");
        await VerifyAsync(game, full: false, progress, cancel);
        cancel.ThrowIfCancellationRequested();
        return Process.Start(new ProcessStartInfo
        {
            FileName = game.Executable, WorkingDirectory = game.Content, UseShellExecute = false
        }) ?? throw new InvalidOperationException("Не удалось запустить игру.");
    }
}
