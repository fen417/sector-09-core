using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Sector09.Desktop;
using Sector09.Distribution;
using static Sector09.Contract;

namespace Sector09.Tests;

internal static class Program
{
    private static int passed;
    private static string root = "", screens = "";

    [STAThread]
    private static int Main(string[] args)
    {
        root = Directory.CreateTempSubdirectory("S09-tests-").FullName;
        screens = Directory.CreateDirectory(args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(root, "screens")).FullName;
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        int exit = 1;
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await Run();
                if (args is [_, "--large"])
                {
                    await LargePackage.Run(root);
                    Expect(true, "physical archive over 2 GiB with production split size");
                }
                Console.WriteLine($"PASS {passed} checks. No external network. Screens: {screens}");
                exit = 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Console.Error.WriteLine("Test workspace retained: " + root);
            }
            finally { app.Shutdown(exit); }
        });
        app.Run();
        if (exit == 0 && !screens.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            string temp = Path.GetFullPath(Path.GetTempPath());
            if (Path.GetDirectoryName(root)!.Equals(Path.TrimEndingDirectorySeparator(temp), StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(root).StartsWith("S09-tests-", StringComparison.Ordinal))
            {
                foreach (var _ in SafePath.RegularFiles(root)) { }
                Directory.Delete(root, recursive: true);
            }
        }
        return exit;
    }

    private static void Expect(bool ok, string property)
    {
        if (!ok) throw new Exception("FAIL: " + property);
        Console.WriteLine("  ok  " + property);
        passed++;
    }

    private static async Task Reject(Func<Task> action, string test)
    {
        try { await action(); }
        catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or InvalidOperationException or JsonException
            or IOException or UnauthorizedAccessException or OperationCanceledException or BadImageFormatException)
        {
            Expect(true, test);
            return;
        }
        throw new Exception("FAIL: accepted " + test);
    }
    private static Task RejectSync(Action action, string test) => Reject(() => { action(); return Task.CompletedTask; }, test);

    private static async Task Run()
    {
        Expect(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Windows x64");
        Expect(Parse("0.8.10") > Parse("0.8.9") && Parse("1.0.0") > Parse("0.99.99"), "numeric version ordering");
        foreach (var name in new[] { "v1.2.3", "1.0.0-beta", "01.2.3", "0.0", "2.3.4.0", "1.0.0\n", "../2.0.0" })
            Expect(!IsVersion(name), "noncanonical version rejected " + name.Trim());

        var first = Fixture.Create(root, "0.8.9");
        var second = Fixture.Create(root, "0.8.10");
        var repeat = Fixture.Create(root, "0.8.9", "-r2");
        Expect(first.Parts.Length >= 2 && first.Manifest.ArchiveSha256 == repeat.Manifest.ArchiveSha256 &&
            first.Manifest.Parts.SequenceEqual(repeat.Manifest.Parts), "reproducible multipart ZIP with matching per-part hashes");
        Expect(Packager.Verify(first.Directory).ArchiveSha256 == first.Manifest.ArchiveSha256, "verify published files locally");
        await RejectSync(() => Packager.Pack(Path.Combine(root, "fake-0.8.9"), Path.Combine(root, "must-not-pack"), "0.8.9"),
            "test player can never pass the production export gate");
        var manifest = first.Manifest;
        await RejectSync(() => Validate(manifest with { FileCount = 200000 }), "ZIP entry limit");
        await RejectSync(() => Validate(manifest with { Exe = "../outside.exe" }), "executable outside root");
        await RejectSync(() => Validate(manifest with { Exe = "NUL.exe" }), "device executable");
        await RejectSync(() => Validate(manifest with { InstalledBytes = -1 }), "negative size");
        await RejectSync(() => Validate(manifest with { Parts = [manifest.Parts[0] with { Name = "../secret" }] }), "untrusted part path");
        await RejectSync(() => Validate(manifest with { Parts = [manifest.Parts[0] with { Bytes = 2L << 30 }] }), "2 GiB asset rejected");
        await RejectSync(() => Read("{\"schema\":1,\"schema\":1}"u8), "duplicate JSON keys");
        var extra = Path.Combine(repeat.Directory, "foreign.txt");
        File.WriteAllText(extra, "keep");
        await RejectSync(() => Packager.Verify(repeat.Directory), "unexpected adjacent files are not uploaded");
        foreach (var name in new[] { ".env", "Assets/Code.cs", "SECTOR09_Data/Managed/test.pdb", "SECTOR09_Data/StreamingAssets/profile.sav",
                     "SECTOR09_Data/Managed/credentials.dll", "game.exe", "ProjectSettings/ProjectSettings.asset", "Credits/privatekey.txt" })
            await RejectSync(() => BuildPolicy.CheckPath(name), "deny export file " + name);
        foreach (var name in new[] { "SECTOR09.exe", "UnityPlayer.dll", "SECTOR09_Data/level0", "SECTOR09_Data/sharedassets0.assets.resS",
            "SECTOR09_Data/Managed/Assembly-CSharp.dll", "Credits/Legacy-LICENSE.txt", "MonoBleedingEdge/etc/mono/4.5/machine.config",
            "SECTOR09_Data/StreamingAssets/Notices/WhiteNoise-CityCast.txt" }) BuildPolicy.CheckPath(name);
        Expect(true, "Unity player, managed assemblies, notices and credits supported");
        string fake = "github_" + "pat_" + new string('X', 48);
        await RejectSync(() => BuildPolicy.Scan(System.Text.Encoding.UTF8.GetBytes(fake), "text"), "credential pattern in text");
        await RejectSync(() => BuildPolicy.Scan(System.Text.Encoding.Unicode.GetBytes(fake), "binary"), "credential pattern in UTF16");
        await RejectSync(() => BuildPolicy.Scan([1, .. System.Text.Encoding.Unicode.GetBytes(fake)], "binary"), "unaligned credential pattern in UTF16");
        BuildPolicy.Scan(System.Text.Encoding.Latin1.GetBytes("field1sk-\0" + new string('q', 48)), "vendor");
        Expect(true, "NUL-separated fields are not concatenated into false tokens");
        var payloadPath = Path.Combine(repeat.Directory, manifest.Parts[0].Name);
        File.Delete(extra);
        File.WriteAllBytes(payloadPath, new byte[first.Parts[0].Length]);
        await RejectSync(() => Packager.Verify(repeat.Directory), "local release hash mismatch");

        var http = new FakeGitHub(first);
        using var feed = new GitHubFeed(http);
        http.Failure = Failure.NoRelease;
        Expect(await feed.GetLatestAsync(default) == null, "GitHub 404 is an empty release channel");
        foreach (var fail in new[] { Failure.Offline, Failure.RateLimit, Failure.BadSize, Failure.WrongRepo, Failure.WrongHost,
            Failure.BadTag, Failure.WrongDigest, Failure.EvilRedirect, Failure.DowngradeRedirect, Failure.Preview,
            Failure.Draft, Failure.UnknownSchema, Failure.BadJson })
        {
            http.Failure = fail;
            await Reject(() => feed.GetLatestAsync(default), "reject release " + fail);
        }
        http.Failure = Failure.BadHistory;
        Expect((await feed.GetLatestAsync(default))?.News.Count == 1, "history outage does not disable a verified release");
        http.Failure = Failure.None;
        http.Redirect = true;
        var release = await feed.GetLatestAsync(default);
        Expect(release?.News.Count == 2 && release.Game.Version == first.Manifest.Version, "pinned CDN and release notes, excluding launcher tags");
        using var zip = new MemoryStream();
        await feed.DownloadAsync(manifest, zip, null, default);
        Expect(zip.ToArray().SequenceEqual(first.Parts.SelectMany(a => a)), "multipart download in exact order");
        http.Redirect = false;
        foreach (var failure in new[] { Failure.BadPart, Failure.Truncated, Failure.Longer })
        {
            http.Failure = failure;
            await Reject(() => feed.DownloadAsync(manifest, Stream.Null, null, default), "reject part " + failure);
        }
        http.Failure = Failure.None;
        await Reject(() => feed.DownloadAsync(manifest with { ArchiveSha256 = new string('3', 64) }, Stream.Null, null, default),
            "reject wrong combined SHA-256");
        await ArchiveTests();
        await InstallerTests(first, second);
        await DesktopTests(first, second);
    }

    private static async Task ArchiveTests()
    {
        string target = Path.Combine(root, "never-created");
        foreach (var (name, attrs, duplicate) in new (string, int, bool)[]
        {
            ("../escaped.txt",0,false), ("..\\escaped.txt",0,false), ("/root/path",0,false), ("C:/backdoor.txt",0,false),
            ("\\\\server\\share\\a",0,false), ("file.txt:alternate",0,false), ("NUL.txt",0,false), ("bad/.. /test",0,false),
            ("LPT9.bin",0,false), ("COM¹.txt",0,false), ("dir./bad",0,false), ("abc\\def",0,false), ("a//b",0,false),
            ("SOMEFI~1.txt",0,false), ("abc",0,true), ("badlink",unchecked((int)0xA1FF0000),false),
            ("junction", (int)FileAttributes.ReparsePoint, false), ("UnityPlayer.dll/child",0,false)
        })
        {
            var attack = Fixture.Malformed(name, attrs, duplicate);
            await Reject(() => GameArchive.ExtractAsync(new MemoryStream(attack.Parts[0]), target, attack.Manifest, null, default), "unsafe archive " + name);
            Expect(!Directory.Exists(target), "rejected before extracting any files");
        }
        var bomb = Fixture.Malformed("large.bin");
        await Reject(() => GameArchive.ExtractAsync(new MemoryStream(bomb.Parts[0]), target, bomb.Manifest with { InstalledBytes = 4 }, null, default),
            "size budget stops decompression");
        Expect(!File.Exists(Path.Combine(root, "escaped.txt")), "no path escaped staging");
    }

    private static async Task InstallerTests(Fixture v1, Fixture v2)
    {
        string path = Directory.CreateDirectory(Path.Combine(root, "Установка игры")).FullName;
        var store = new StateStore(Path.Combine(root, "state"));
        var wire = new FakeGitHub(v1);
        using var source = new GitHubFeed(wire);
        var sut = new Installer(store, source);
        string foreign = Path.Combine(path, "документ.txt");
        File.WriteAllText(foreign, "foreign");
        var game = await sut.InstallAsync(v1.Manifest, path, null, default);
        string save = Path.Combine(game.Content, "save.slot");
        File.WriteAllText(save, "test save");
        Expect(game == store.Load().Current && !File.Exists(Path.Combine(game.Content, "probe.ran")), "first install never starts the game");
        wire.Failure = Failure.Offline;
        int before = wire.Requests;
        using (var process = await sut.PlayAsync(null, default))
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Expect(process.ExitCode == 0 && wire.Requests == before &&
                File.ReadAllText(Path.Combine(game.Content, "probe.ran")) == game.Content, "explicit offline launch, actual Windows EXE, working directory");
        }
        wire.Build = v2;
        wire.Failure = Failure.BadPart;
        await Reject(() => sut.InstallAsync(v2.Manifest, path, null, default), "download failure");
        Expect(store.Load().Current == game, "bad download leaves current game intact");
        wire.Failure = Failure.None;
        var broken = new Installer(store, source) { BeforeCommit = () => throw new IOException("simulated filesystem failure") };
        await Reject(() => broken.InstallAsync(v2.Manifest, path, null, default), "failure after staging and before commit");
        Expect(store.Load().Current == game && Directory.GetDirectories(Path.Combine(path, "Sector09.files")).Length == 1,
            "rollback after finalization fault, no partial version");
        using (var cancelled = new CancellationTokenSource())
        {
            var progress = new CancelAfterExtract(cancelled);
            await Reject(() => sut.InstallAsync(v2.Manifest, path, progress, cancelled.Token), "cancel extraction");
            Expect(cancelled.IsCancellationRequested && store.Load().Current == game, "cancelled install left previous game active");
        }
        var updated = await sut.InstallAsync(v2.Manifest, path, null, default);
        Expect(store.Load() == new InstallState(updated, game) && game.IsPresent() && updated.IsPresent(), "atomic version switch and retained rollback");
        await Reject(() => sut.InstallAsync(v1.Manifest, path, null, default), "no implicit downgrade");
        Expect(await sut.RollbackAsync(null, default) == game && store.Load().Current == game, "explicit verified rollback");
        Expect(File.ReadAllText(save) == "test save" && File.ReadAllText(foreign) == "foreign", "saves and unrelated files untouched");
        var unknown = Path.Combine(game.Content, "untrusted.dll");
        File.WriteAllText(unknown, "unlisted");
        await Reject(() => sut.PlayAsync(null, default), "block unexpected executable code");
        File.Delete(unknown);
        byte[] body = File.ReadAllBytes(game.Executable);
        body[^1] ^= 3;
        File.WriteAllBytes(game.Executable, body);
        await Reject(() => sut.PlayAsync(null, default), "block same-length executable tampering");
        await sut.RollbackAsync(null, default);
        await Reject(() => sut.RollbackAsync(null, default), "corrupted rollback target rejected");
        Expect(store.Load().Current == updated, "failed rollback keeps good install active");
    }

    private sealed class CancelAfterExtract(CancellationTokenSource cancellation) : IProgress<Transfer>
    {
        public void Report(Transfer t) { if (t.Stage == Step.Extract && t.Done > 0) cancellation.Cancel(); }
    }

    private static void Click(Button item)
    {
        if (!item.IsEnabled || item.Visibility != Visibility.Visible) throw new Exception("Control unavailable: " + item.Name);
        item.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, item));
    }

    private static async Task DesktopTests(Fixture v1, Fixture v2)
    {
        var store = new StateStore(Path.Combine(root, "window-state"));
        var handler = new FakeGitHub(v1) { Failure = Failure.NoRelease };
        using var api = new GitHubFeed(handler);
        var window = new MainWindow(store, api);
        void Shot(string slug, double scale = 1) => App.Snapshot(window, Path.Combine(screens, slug + ".png"), scale);
        await window.CheckAsync();
        Expect(window.ActionLabel.Text == "Проверить" && window.Status.Text.Contains("не опубликована"), "WPF empty channel");
        Shot("empty");
        handler.Failure = Failure.Offline;
        Click(window.MainAction);
        await window.Pending;
        Expect(window.ActionLabel.Text == "Повторить", "WPF offline before first install");
        Shot("offline");
        handler.Failure = Failure.None;
        Click(window.MainAction);
        await window.Pending;
        Expect(window.ActionLabel.Text == "Установить", "WPF install once a release appears");
        Shot("install");
        Click(window.NewsButton);
        Expect(window.NewsList.Children.Count == 8, "WPF two sanitized release notes");
        Shot("news");
        Click(window.Back);
        Click(window.MainAction);
        string custom = Directory.CreateDirectory(Path.Combine(root, "Своя папка")).FullName;
        window.SelectLocation(custom);
        Expect(window.Overlay.Visibility == Visibility.Visible && window.PathText.Text == Path.Combine(custom, "SECTOR 09") &&
            window.ConfirmInstall.IsEnabled, "WPF chooses install directory before writing");
        Shot("path");
        Click(window.ConfirmInstall);
        await window.Pending;
        Expect(window.ActionLabel.Text == "Играть" && store.Load().Current?.Root == Path.Combine(custom, "SECTOR 09"), "WPF install to selected folder");
        Shot("play");
        int online = handler.Requests;
        handler.Failure = Failure.Offline;
        await window.CheckAsync();
        Expect(window.ActionLabel.Text == "Играть" && window.NetworkLabel.Text == "Нет связи", "WPF keeps Play while offline");
        Shot("play-offline");
        Click(window.MainAction);
        await window.Pending;
        var clock = Stopwatch.StartNew();
        while (window.ActionLabel.Text == "В игре" && clock.Elapsed.TotalSeconds < 10) await Task.Delay(30);
        Expect(File.Exists(Path.Combine(store.Load().Current!.Content, "probe.ran")) && handler.Requests == online + 1,
            "WPF play button launched the offline test EXE with no network requests");
        handler.Build = v2;
        handler.Failure = Failure.None;
        await window.CheckAsync();
        Expect(window.ActionLabel.Text == "Обновить" && window.PlayCurrent.Visibility == Visibility.Visible, "WPF update supersedes play with offline fallback");
        Shot("update");
        Shot("update-small", 0.75);
        handler.PauseAt = 1;
        Click(window.MainAction);
        await handler.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Expect(window.ActionLabel.Text == "Отменить" && window.Busy.Visibility == Visibility.Visible && window.Bar.Value is > 0 and < 100, "WPF partial progress and cancellation");
        Shot("download");
        Click(window.MainAction);
        await window.Pending;
        Expect(store.Load().Current?.Version == v1.Manifest.Version && window.ActionLabel.Text == "Обновить", "WPF cancel leaves first version");
        handler.PauseAt = null;
        handler.Failure = Failure.BadPart;
        Click(window.MainAction);
        await window.Pending;
        Expect(window.Status.Text == "Обновление не установлено" && window.ActionLabel.Text == "Обновить", "WPF hash failure and retry");
        Shot("failure");
        handler.Failure = Failure.None;
        Click(window.MainAction);
        await window.Pending;
        Expect(window.ActionLabel.Text == "Играть" && store.Load().Current?.Version == v2.Manifest.Version, "WPF successful retry");
        Click(window.SettingsButton);
        Shot("settings");
        Click(window.Licenses);
        Expect(window.PanelTitle.Text == "Лицензии" && window.NewsList.Children.Count > 20, "embedded OFL and .NET license viewer");
        Shot("credits");
        Click(window.Back);
        Click(window.SettingsButton);
        Click(window.Verify);
        await window.Pending;
        Expect(window.Status.Text == "Все файлы в порядке", "WPF full integrity verification");
        Click(window.SettingsButton);
        Click(window.Rollback);
        await window.Pending;
        Expect(window.ActionLabel.Text == "Обновить" && store.Load().Current?.Version == v1.Manifest.Version, "WPF rollback button");
        window.Close();
    }
}
