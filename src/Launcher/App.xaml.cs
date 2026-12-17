using System.Text.Json;
using System.Windows.Media.Imaging;

namespace Sector09.Desktop;

public partial class App : Application
{
    private Mutex? instance;
    private GitHubFeed? feed;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool diagnostics = e.Args is ["--diagnostics"];
        if (!diagnostics)
        {
            instance = new Mutex(true, @"Local\Sector09.Launcher.1", out bool first);
            if (!first) { Shutdown(); return; }
        }
        feed = new GitHubFeed();
        var window = new MainWindow(StateStore.Default, feed);
        MainWindow = window;
        if (diagnostics)
        {
            // Read-only startup through the production feed. This captures only the WPF visual tree.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                var dir = Directory.CreateTempSubdirectory("Sector09-launcher-").FullName;
                await window.CheckAsync();
                Snapshot(window, Path.Combine(dir, "startup.png"));
                File.WriteAllText(Path.Combine(dir, "startup.json"), JsonSerializer.Serialize(new
                {
                    windowsX64 = Environment.Is64BitProcess, status = window.Status.Text, action = window.ActionLabel.Text,
                    network = window.NetworkLabel.Text, local = window.LocalVersion.Text, remote = window.RemoteVersion.Text
                }, Contract.Json));
                Shutdown(0);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError(ex.GetType().Name);
                Shutdown(2);
            }
            return;
        }

        var rect = SystemParameters.WorkArea;
        double scale = Math.Min(1, Math.Min((rect.Width - 22) / 1160, (rect.Height - 22) / 684));
        window.Width = 1160 * scale;
        window.Height = 684 * scale;
        window.Show();
        await window.CheckAsync();
    }

    internal static void Snapshot(MainWindow window, string file, double scale = 1)
    {
        FrameworkElement view = window.View;
        int w = (int)Math.Round(1160 * scale), h = (int)Math.Round(684 * scale);
        view.Measure(new(w, h));
        view.Arrange(new Rect(0, 0, w, h));
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(file, FileMode.CreateNew);
        encoder.Save(stream);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        feed?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}
