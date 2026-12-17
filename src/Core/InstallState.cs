using System.Text.Json;
using static Sector09.Contract;

namespace Sector09;

public sealed record Installed(string Root, string Version, string Id, string Exe, string ExeSha256, string InventorySha256)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Folder => Path.Combine(Root, "Sector09.files", $"v{Version}-{Id}");
    [System.Text.Json.Serialization.JsonIgnore]
    public string Content => Path.Combine(Folder, "game");
    [System.Text.Json.Serialization.JsonIgnore]
    public string Executable => Path.Combine(Content, Exe);

    internal void ValidateMetadata()
    {
        Parse(Version);
        CheckExe(Exe);
        Require(Guid.TryParseExact(Id, "N", out _) && IsHash(ExeSha256) && IsHash(InventorySha256) &&
            !string.IsNullOrWhiteSpace(Root) && Path.IsPathFullyQualified(Root), "Запись об установке повреждена.");
    }

    public bool IsPresent()
    {
        try
        {
            ValidateMetadata();
            SafePath.LocalFolder(Root);
            SafePath.CheckLine(Executable);
            SafePath.CheckLine(Path.Combine(Folder, "inventory.json"));
            return File.Exists(Executable) && File.Exists(Path.Combine(Folder, "inventory.json")) && File.Exists(Path.Combine(Content, "UnityPlayer.dll"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        { return false; }
    }
}

public sealed record InstallState(Installed? Current, Installed? Previous)
{
    public static readonly InstallState Empty = new(null, null);
}

public sealed class StateStore(string directory)
{
    private string StateFile => Path.Combine(directory, "installed.json");
    private string Backup => StateFile + ".bak";
    public static StateStore Default => new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Sector09", "Launcher"));

    public InstallState Load()
    {
        SafePath.LocalFolder(directory);
        if (!File.Exists(StateFile) && !File.Exists(Backup)) return InstallState.Empty;
        try { return ReadState(StateFile); }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or ArgumentException)
        {
            if (!File.Exists(Backup)) throw new InvalidDataException("Не удалось прочитать сведения об установке.", e);
            return ReadState(Backup);
        }
    }

    private static InstallState ReadState(string file)
    {
        SafePath.CheckLine(file);
        Require(new FileInfo(file).Length is > 0 and < 65536, "Некорректный размер записи об установке.");
        var state = JsonSerializer.Deserialize<InstallState>(File.ReadAllBytes(file), Json);
        Require(state?.Current != null, "Неизвестная версия записи об установке.");
        state.Current.ValidateMetadata();
        state.Previous?.ValidateMetadata();
        return state;
    }

    internal IDisposable Lock()
    {
        SafePath.LocalFolder(directory);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "install.lock");
        SafePath.CheckLine(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal void Save(InstallState state)
    {
        Require(state.Current != null, "Нечего активировать.");
        state.Current.ValidateMetadata();
        state.Previous?.ValidateMetadata();
        SafePath.CheckLine(StateFile);
        SafePath.CheckLine(Backup);
        string temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, state, Json);
                output.Flush(flushToDisk: true);
            }
            if (File.Exists(StateFile)) File.Replace(temp, StateFile, Backup, ignoreMetadataErrors: false);
            else File.Move(temp, StateFile, overwrite: false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
