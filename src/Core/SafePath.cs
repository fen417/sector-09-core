using System.Text;
using System.Text.RegularExpressions;
using static Sector09.Contract;

namespace Sector09;

public static partial class SafePath
{
    [GeneratedRegex(@"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|CLOCK\$|(?:COM|LPT)[0-9¹²³]) *(\.|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Device();

    public static void Segment(string name)
    {
        Require(name.Length is > 0 and <= 180 && name[^1] is not ('.' or ' ') && name[0] != ' ' &&
            !Device().IsMatch(name) && name.IndexOfAny(['/', '\\', ':', '*', '?', '<', '>', '"', '|', '~']) < 0 &&
            !name.Any(c => char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069') &&
            name.IsNormalized(NormalizationForm.FormC), "Небезопасное имя файла или папки.");
    }

    public static string Child(string root, string relative)
    {
        Require(!string.IsNullOrWhiteSpace(relative) && relative.Length <= 500 && !Path.IsPathRooted(relative),
            "Архив содержит абсолютный или пустой путь.");
        string[] pieces = relative.Split('/');
        Require(pieces.Length <= 32, "Слишком глубокая структура архива.");
        foreach (var part in pieces) Segment(part);
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        string result = Path.GetFullPath(Path.Combine(prefix, relative));
        Require(result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase), "Выход за пределы папки игры.");
        return result;
    }

    public static string LocalFolder(string path)
    {
        Require(OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(path) && path.Length > 2 &&
            char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
            !path.AsSpan(2).Contains(':') && !path.Contains('/'), "Выберите папку на локальном диске Windows.");
        string full = Path.GetFullPath(path);
        Require(string.Equals(Path.TrimEndingDirectorySeparator(full), Path.TrimEndingDirectorySeparator(path),
            StringComparison.OrdinalIgnoreCase), "Выберите полный путь без переходов между папками.");
        var drive = new DriveInfo(full[..3]);
        Require(drive.DriveType is DriveType.Fixed or DriveType.Removable, "Для игры нужен локальный диск.");
        CheckLine(full);
        return full;
    }

    public static void CheckLine(string absolute)
    {
        string root = Path.GetPathRoot(absolute) ?? throw new InvalidDataException("У папки нет диска.");
        string path = root;
        foreach (string p in absolute[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            Require(p is not "." and not ".." && !p.EndsWith('.') && !p.EndsWith(' ') && !Device().IsMatch(p),
                "Неподходящее имя папки.");
            path = Path.Combine(path, p);
            try
            {
                Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), "Ссылки и точки подключения не поддерживаются.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public static IEnumerable<string> RegularFiles(string root)
    {
        CheckLine(root);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? folder))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var attrs = File.GetAttributes(path);
                Require((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0, "Обнаружена ссылка или устройство.");
                if (attrs.HasFlag(FileAttributes.Directory)) pending.Push(path);
                else yield return path;
            }
        }
    }
}
