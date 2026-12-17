using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Windows.Input;

namespace Sector09.Desktop;

internal enum Connection { Checking, Online, Empty, Offline, Unverified }
internal enum Intent { Fetch, Install, Update, Play, Cancel, Repair }
internal enum Work { Install, Play, Check, Rollback }

public partial class MainWindow : Window
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private readonly StateStore store;
    private readonly IGameFeed feed;
    private readonly Installer installer;
    private InstallState state = InstallState.Empty;
    private Installed? current;
    private Release? release;
    private Connection connection = Connection.Checking;
    private Intent intent;
    private string location = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Games", "SECTOR 09");
    private string? problem;
    private string? notice;
    private bool repair, closePending, gameRunning, starting, pathChanged;
    private CancellationTokenSource? operation, checking;
    private Process? gameProcess;
    internal Task Pending { get; private set; } = Task.CompletedTask;

    internal MainWindow(StateStore store, IGameFeed feed)
    {
        this.store = store;
        this.feed = feed;
        installer = new(store, feed);
        InitializeComponent();
        AppVersion.Text = $"Лаунчер SECTOR 09   ·   {typeof(App).Assembly.GetName().Version!.ToString(3)}   ·   Windows x64";
        ReadLocal();
        ShowState();
    }

    private void ReadLocal()
    {
        try
        {
            state = store.Load();
            current = state.Current?.IsPresent() == true ? state.Current : null;
            if (state.Current != null && !pathChanged) location = state.Current.Root;
        }
        catch (Exception ex) when (Expected(ex))
        {
            state = InstallState.Empty;
            current = null;
            problem = Describe(ex);
        }
    }

    internal async Task CheckAsync()
    {
        if (checking != null || operation != null) return;
        using var check = checking = new CancellationTokenSource();
        connection = Connection.Checking;
        notice = problem = null;
        release = null;
        ReadLocal();
        ShowState();
        try
        {
            var found = await feed.GetLatestAsync(check.Token);
            if (check.IsCancellationRequested) return;
            release = found;
            connection = found == null ? Connection.Empty : Connection.Online;
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested) { connection = Connection.Offline; }
        catch (Exception ex) when (Expected(ex))
        {
            connection = ex is HttpRequestException or OperationCanceledException or IOException
                ? Connection.Offline : Connection.Unverified;
            problem = Describe(ex);
        }
        finally
        {
            checking = null;
            if (operation == null) ShowState();
            if (Overlay.Visibility == Visibility.Visible && Notes.Visibility == Visibility.Visible && PanelTitle.Text == "Обновления") FillNews();
        }
    }

    private static bool Expected(Exception e) => e is HttpRequestException or IOException or InvalidDataException or
        ArgumentException or NotSupportedException or UnauthorizedAccessException or OperationCanceledException or
        JsonException or Win32Exception or BadImageFormatException or InvalidOperationException or System.Security.SecurityException;

    private static string Describe(Exception e) => e switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden } =>
            "GitHub ограничил число запросов. Повторите проверку позже.",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "Файлы выпуска недоступны. Проверьте обновления ещё раз.",
        HttpRequestException => "Не удалось связаться с GitHub. Проверьте подключение к интернету.",
        OperationCanceledException => "Время ожидания истекло. Попробуйте ещё раз.",
        UnauthorizedAccessException or System.Security.SecurityException => "Нет доступа к папке. Выберите папку, доступную для записи.",
        JsonException => "Не удалось прочитать данные версии. Повторите проверку.",
        InvalidDataException invalid when invalid.Message.Length <= 150 => invalid.Message,
        InvalidDataException or BadImageFormatException => "Сборка не прошла проверку. Установка остановлена.",
        IOException io when (io.HResult & 0xffff) is 112 or 39 => "На диске недостаточно места.",
        IOException => "Не удалось прочитать или записать файл. Проверьте диск и доступ к папке.",
        Win32Exception => "Windows не удалось запустить игру. Проверьте файлы в настройках.",
        _ => "Не удалось завершить операцию. Проверьте папку игры и повторите попытку."
    };

    internal static string Size(long bytes)
    {
        double n = bytes;
        string[] units = ["Б", "КиБ", "МиБ", "ГиБ", "ТиБ"];
        int i = 0;
        while (n >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
        return n.ToString(i == 0 ? "0" : "0.#", Ru) + " " + units[i];
    }

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private void SetAction(Intent action, string caption, string icon, bool active = true)
    {
        intent = action;
        ActionLabel.Text = caption;
        ActionIcon.Data = icon.Length == 0 ? null : (Geometry)FindResource(icon);
        ActionIcon.Fill = icon == "PlayIcon" ? (Brush)FindResource("Ink") : null;
        ActionIcon.Visibility = Visible(icon.Length > 0);
        MainAction.IsEnabled = active;
        System.Windows.Automation.AutomationProperties.SetName(MainAction, caption);
    }

    private void ShowState()
    {
        var game = release?.Game;
        var local = current;
        var update = local != null && game != null && Contract.Parse(game.Version) > Contract.Parse(local.Version);
        bool busy = operation != null;
        Details.Visibility = Visible(!busy);
        Busy.Visibility = Visible(busy);
        RefreshButton.IsEnabled = !busy && checking == null;
        NewsButton.IsEnabled = SettingsButton.IsEnabled = Story.IsEnabled = !busy;
        PlayCurrent.Visibility = Visible(update && !busy && !gameRunning);
        PlayCurrent.Content = "Играть в версию " + local?.Version;
        NetworkLabel.Text = connection switch
        {
            Connection.Checking => "Проверяем связь",
            Connection.Empty or Connection.Online => "На связи",
            Connection.Offline => "Нет связи",
            _ => "Ошибка проверки"
        };
        Signal.Fill = connection switch
        {
            Connection.Empty or Connection.Online => new SolidColorBrush(Color.FromRgb(121, 221, 176)),
            Connection.Checking => (Brush)FindResource("Soft"),
            _ => (Brush)FindResource("Accent")
        };
        if (busy)
        {
            SetAction(Intent.Cancel, "Отменить", "CloseIcon");
            return;
        }

        LocalVersion.Text = local?.Version ?? (state.Current == null ? "—" : "Не найдена");
        RemoteVersion.Text = game?.Version ?? "—";
        FolderText.Text = local == null && !pathChanged ? "Выбрать папку" : location;
        FolderButton.ToolTip = location;
        Story.Visibility = Visible(release?.News.Count > 0);
        if (release?.News.FirstOrDefault() is { } note)
        {
            StoryTitle.Text = "Обновление " + note.Version;
            StoryDate.Text = note.PublishedAt.LocalDateTime.ToString("d MMMM yyyy", Ru);
            StoryText.Text = Preview(note);
        }

        string title, detail;
        if (gameRunning)
        {
            title = "Игра запущена";
            detail = "Закройте игру, чтобы установить обновления или проверить файлы.";
            SetAction(Intent.Play, "В игре", "PlayIcon", false);
        }
        else if (update)
        {
            title = "Доступно обновление";
            detail = $"Загрузка {Size(game!.ArchiveBytes)}   •   Размер игры после установки {Size(game.InstalledBytes)}";
            SetAction(Intent.Update, "Обновить", "DownloadIcon");
        }
        else if (local != null)
        {
            title = connection is Connection.Offline or Connection.Unverified ? "Можно играть без сети" : "Игра готова к запуску";
            detail = connection switch
            {
                Connection.Online => game!.Version == local.Version ? "Установлена последняя версия." : "Версия на компьютере новее опубликованной.",
                Connection.Checking => "Проверяем обновления. Игру уже можно запустить.",
                Connection.Empty => "Новых выпусков для Windows пока нет.",
                _ => "Проверим обновления при следующем подключении."
            };
            SetAction(Intent.Play, "Играть", "PlayIcon");
        }
        else if (game != null)
        {
            title = state.Current == null ? "Игра готова к установке" : "Папка игры недоступна";
            detail = state.Current == null ? $"Загрузка {Size(game.ArchiveBytes)}   •   На диске {Size(game.InstalledBytes)}"
                : "Подключите диск и запустите проверку или установите игру заново.";
            SetAction(Intent.Install, state.Current == null ? "Установить" : "Восстановить", "DownloadIcon");
        }
        else if (connection == Connection.Checking)
        {
            title = "Проверяем обновления";
            detail = "Ищем последнюю версию для Windows.";
            SetAction(Intent.Fetch, "Проверяем…", "", false);
        }
        else if (connection == Connection.Empty)
        {
            title = "Игра ещё не опубликована";
            detail = "Установка станет доступна после выхода первой версии для Windows.";
            SetAction(Intent.Fetch, "Проверить", "RefreshIcon");
        }
        else
        {
            title = connection == Connection.Offline ? "Нет связи с сервером" : "Не удалось проверить выпуск";
            detail = "Повторите проверку через некоторое время.";
            SetAction(Intent.Fetch, "Повторить", "RefreshIcon");
        }
        if (repair && local != null && game != null && !update && !gameRunning && game.Version == local.Version)
        {
            title = "Нужно восстановить файлы";
            SetAction(Intent.Repair, "Восстановить", "DownloadIcon");
        }
        Status.Text = notice ?? title;
        Detail.Text = problem ?? detail;
        Detail.Foreground = (Brush)FindResource(problem == null ? "Soft" : "Accent");
        Detail.ToolTip = Detail.Text;
    }

    private static string Preview(News note)
    {
        var line = note.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault()?.TrimStart('#', '*', '-', ' ');
        return string.IsNullOrWhiteSpace(line) ? "Открыть историю версий" : line;
    }

    private void PrimaryClick(object sender, RoutedEventArgs e)
    {
        switch (intent)
        {
            case Intent.Fetch: Pending = CheckAsync(); break;
            case Intent.Install: case Intent.Repair: Prepare(true); break;
            case Intent.Update: Pending = ExecuteAsync(Work.Install); break;
            case Intent.Play: Pending = ExecuteAsync(Work.Play); break;
            case Intent.Cancel:
                operation?.Cancel();
                SetAction(Intent.Cancel, "Отменяем…", "", false);
                break;
        }
    }

    private void Refresh(object sender, RoutedEventArgs e) => Pending = CheckAsync();
    private void PlayExisting(object sender, RoutedEventArgs e) => Pending = ExecuteAsync(Work.Play);
    private void StartInstall(object sender, RoutedEventArgs e) => Pending = ExecuteAsync(Work.Install);
    private void CheckFiles(object sender, RoutedEventArgs e) => Pending = ExecuteAsync(Work.Check);
    private void RestorePrevious(object sender, RoutedEventArgs e) => Pending = ExecuteAsync(Work.Rollback);
    private void Reinstall(object sender, RoutedEventArgs e) => Prepare(true);
    private void ShowSettings(object sender, RoutedEventArgs e) => Prepare(false);
    private void OpenStorage(object sender, RoutedEventArgs e) => Prepare(current == null && release != null);

    private async Task ExecuteAsync(Work work)
    {
        if (operation != null || gameRunning) return;
        var game = release?.Game;
        if (work == Work.Install && game == null) return;
        string installLocation = location;
        checking?.Cancel();
        HidePanel();
        using var cts = operation = new CancellationTokenSource();
        var local = current;
        problem = notice = null;
        ShowState();
        var time = Stopwatch.StartNew();
        long last = -100;
        Step? stage = null;
        var progress = new Callback(t =>
        {
            if (t.Done == 0 && t.Stage == Step.Download) return;
            long now = time.ElapsedMilliseconds;
            if (t.Stage == stage && now - last < 100 && t.Done != t.Total) return;
            stage = t.Stage;
            last = now;
            Dispatcher.InvokeAsync(() =>
            {
                if (operation == cts) ShowProgress(t, time.Elapsed.TotalSeconds);
            });
        });
        ShowProgress(new(work == Work.Install ? Step.Download : Step.Check, 0, work == Work.Install ? game!.ArchiveBytes : 0), 0);
        try
        {
            switch (work)
            {
                case Work.Install:
                    await Task.Run(() => installer.InstallAsync(game!, installLocation, progress, cts.Token));
                    notice = local == null ? "Игра установлена" : "Игра обновлена";
                    pathChanged = repair = false;
                    break;
                case Work.Play:
                    gameProcess = await Task.Run(() => installer.PlayAsync(progress, cts.Token));
                    gameRunning = true;
                    _ = WatchGameAsync(gameProcess);
                    break;
                case Work.Check:
                    if (local == null) return;
                    await Task.Run(() => Installer.VerifyAsync(local, true, progress, cts.Token));
                    notice = "Все файлы в порядке";
                    repair = false;
                    break;
                case Work.Rollback:
                    var restored = await Task.Run(() => installer.RollbackAsync(progress, cts.Token));
                    notice = $"Восстановлена версия {restored.Version}";
                    pathChanged = repair = false;
                    break;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            notice = work == Work.Install ? "Загрузка отменена" : "Операция отменена";
        }
        catch (Exception ex) when (Expected(ex))
        {
            if (work is Work.Check or Work.Play && ex is InvalidDataException or BadImageFormatException) repair = true;
            notice = work switch
            {
                Work.Install => local == null ? "Установка не завершена" : "Обновление не установлено",
                Work.Play => "Не удалось запустить игру",
                Work.Rollback => "Не удалось вернуть версию",
                _ => "Проверка не пройдена"
            };
            problem = Describe(ex);
        }
        finally
        {
            operation = null;
            ReadLocal();
            ShowState();
            if (closePending) Close();
        }
    }

    private async Task WatchGameAsync(Process process)
    {
        try { await process.WaitForExitAsync(); }
        catch (InvalidOperationException) { }
        finally
        {
            process.Dispose();
            gameProcess = null;
            gameRunning = false;
            ShowState();
        }
    }

    private sealed class Callback(Action<Transfer> post) : IProgress<Transfer>
    {
        public void Report(Transfer value) => post(value);
    }

    internal void ShowProgress(Transfer t, double seconds)
    {
        var percent = t.Total > 0 ? Math.Clamp(100.0 * t.Done / t.Total, 0, 100) : 0;
        Bar.Value = percent;
        Percentage.Text = percent.ToString("0.#", Ru) + "%";
        TransferTitle.Text = t.Stage switch
        {
            Step.Download => "Загрузка игры",
            Step.Extract => "Распаковка файлов",
            Step.Check => "Проверка файлов",
            _ => "Завершение установки"
        };
        string suffix = "";
        if (t.Stage == Step.Download && seconds > 1 && t.Done > 0)
        {
            double speed = t.Done / seconds;
            var eta = TimeSpan.FromSeconds(Math.Min(86400, (t.Total - t.Done) / speed));
            suffix = $"    •    {Size((long)speed)}/с    •    Осталось " + eta.ToString(eta.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");
        }
        TransferDetail.Text = t.Stage == Step.Activate ? "Сохраняем новую версию" : t.Total <= 0 ?
            "Подготовка" : $"{Size(t.Done)} из {Size(t.Total)}" + suffix;
        if (t.Stage == Step.Activate) SetAction(Intent.Cancel, "Завершение…", "", false);
    }

    private void ShowNews(object sender, RoutedEventArgs e)
    {
        OpenPanel("Обновления", true);
        FillNews();
    }

    private void ShowLicenses(object sender, RoutedEventArgs e)
    {
        OpenPanel("Лицензии", true);
        NewsList.Children.Clear();
        var notices = new[]
        {
            ("Barlow Condensed", "Barlow-Condensed-OFL.txt"),
            (".NET Runtime", "Runtime-LICENSE.txt"),
            ("Windows Desktop", "Desktop-LICENSE.txt"),
            ("Сторонние компоненты .NET", "Runtime-NOTICES.txt")
        };
        foreach (var (title, file) in notices)
        {
            var uri = new Uri($"pack://application:,,,/Sector09.Launcher;component/Assets/{file}", UriKind.Absolute);
            using var reader = new StreamReader(Application.GetResourceStream(uri).Stream);
            NewsList.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Accent"), Margin = new(0, 0, 0, 12) });
            foreach (var paragraph in reader.ReadToEnd().Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
                NewsList.Children.Add(new TextBlock { Text = paragraph, TextWrapping = TextWrapping.Wrap,
                    Style = (Style)FindResource("Hint"), Margin = new(0, 0, 0, 12) });
        }
        Notes.ScrollToTop();
    }

    private void FillNews()
    {
        NewsList.Children.Clear();
        if (release == null)
        {
            NewsList.Children.Add(new TextBlock { Text = connection == Connection.Empty ? "Для Windows пока нет опубликованных версий."
                : connection == Connection.Checking ? "Проверяем обновления…" : "Не удалось загрузить историю версий. Проверьте подключение.",
                TextWrapping = TextWrapping.Wrap, FontSize = 16 });
            return;
        }
        foreach (var note in release.News)
        {
            var title = new TextBlock { Text = "Версия " + note.Version, FontWeight = FontWeights.SemiBold, FontSize = 20,
                Foreground = (Brush)FindResource("Accent") };
            NewsList.Children.Add(title);
            NewsList.Children.Add(new TextBlock { Text = note.PublishedAt.LocalDateTime.ToString("d MMMM yyyy", Ru),
                Style = (Style)FindResource("Hint"), Margin = new(0, 4, 0, 13) });
            NewsList.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(note.Body) ? "Описание выпуска не добавлено." : note.Body,
                TextWrapping = TextWrapping.Wrap, LineHeight = 23, FontSize = 15 });
            NewsList.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
                Height = 1, Margin = new(0, 24, 0, 24) });
        }
        Notes.ScrollToTop();
    }

    private void OpenPanel(string title, bool news)
    {
        PanelTitle.Text = title;
        Overlay.Visibility = Visibility.Visible;
        Home.IsEnabled = false;
        Notes.Visibility = Visible(news);
        Storage.Visibility = About.Visibility = Visible(!news);
        Back.Focus();
    }

    private void Prepare(bool confirm)
    {
        starting = confirm;
        OpenPanel(confirm ? current == null ? "Установка игры" : "Восстановление игры" : "Настройки", false);
        Browse.Visibility = Visible(current == null || confirm);
        InstallPanel.Visibility = Visible(confirm);
        Maintenance.Visibility = Visible(!confirm && (current != null || state.Previous != null));
        Verify.Visibility = Visible(current != null);
        Verify.IsEnabled = !gameRunning;
        Repair.Visibility = Visible(current != null && release != null && Contract.Parse(release.Game.Version) >= Contract.Parse(current.Version));
        Repair.IsEnabled = !gameRunning;
        Rollback.Visibility = Visible(state.Previous != null);
        Rollback.Content = "Вернуться к версии " + state.Previous?.Version;
        Rollback.IsEnabled = !gameRunning;
        ConfirmText.Text = current == null ? "Установить" : "Восстановить";
        System.Windows.Automation.AutomationProperties.SetName(ConfirmInstall, ConfirmText.Text);
        ConfirmInfo.Text = "Файлы появятся в отдельной папке Sector09.files. После установки нажмите «Играть».";
        UpdateSpace();
    }

    internal void SelectLocation(string chosen)
    {
        string parent = SafePath.LocalFolder(chosen);
        location = string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(parent)), "SECTOR 09", StringComparison.OrdinalIgnoreCase)
            ? parent : Path.Combine(parent, "SECTOR 09");
        pathChanged = true;
        UpdateSpace();
        ShowState();
    }

    private void BrowseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Выберите место установки SECTOR 09", Multiselect = false };
        if (Directory.Exists(location)) dialog.InitialDirectory = location;
        try
        {
            if (dialog.ShowDialog(this) == true) SelectLocation(dialog.FolderName);
        }
        catch (Exception ex) when (Expected(ex)) { StorageWarning.Text = Describe(ex); }
    }

    private void UpdateSpace()
    {
        PathText.Text = location;
        PathText.ToolTip = location;
        StorageWarning.Text = "";
        ConfirmInstall.IsEnabled = false;
        Space.Text = "";
        try
        {
            string path = SafePath.LocalFolder(location);
            long free = new DriveInfo(path[..3]).AvailableFreeSpace;
            Space.Text = "Свободно на диске " + Size(free);
            if (starting && release != null)
            {
                long required = Installer.RequiredBytes(release.Game);
                Space.Text = $"Загрузка {Size(release.Game.ArchiveBytes)}   •   Игра {Size(release.Game.InstalledBytes)}\n" +
                    $"Для установки нужно {Size(required)}   •   Свободно {Size(free)}";
                if (required > free) StorageWarning.Text = "Выберите диск, на котором больше свободного места.";
                else ConfirmInstall.IsEnabled = !gameRunning;
            }
        }
        catch (Exception ex) when (Expected(ex)) { StorageWarning.Text = Describe(ex); }
    }

    private void HidePanel()
    {
        Overlay.Visibility = Visibility.Collapsed;
        Home.IsEnabled = true;
        if (current != null && pathChanged)
        {
            location = current.Root;
            pathChanged = false;
            ShowState();
        }
        MainAction.Focus();
    }
    private void ClosePanel(object sender, RoutedEventArgs e) => HidePanel();
    private void CloseShade(object sender, MouseButtonEventArgs e) => HidePanel();
    private void Drag(object sender, MouseButtonEventArgs e) { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); }
    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Exit(object sender, RoutedEventArgs e) => Close();
    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Overlay.Visibility == Visibility.Visible) { HidePanel(); e.Handled = true; }
        if (e.Key == Key.F5 && operation == null && Overlay.Visibility != Visibility.Visible) { Pending = CheckAsync(); e.Handled = true; }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        checking?.Cancel();
        if (operation == null) return;
        e.Cancel = closePending = true;
        operation.Cancel();
    }
}
