using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;
using static Sector09.Contract;

namespace Sector09.Distribution;

internal static partial class BuildPolicy
{
    public const string Player = "SECTOR09.exe";
    private static readonly HashSet<string> Engine = new(StringComparer.OrdinalIgnoreCase)
    {
        Player, "UnityPlayer.dll", "UnityCrashHandler64.exe", "GameAssembly.dll", "baselib.dll", "WinPixEventRuntime.dll",
        "AMDUnityPlugin.dll", "NVUnityPlugin.dll", "nvngx_dlss.dll", "dstorage.dll", "dstoragecore.dll",
        "D3D12/D3D12Core.dll", "D3D12/d3d12SDKLayers.dll", "D3D12/D3D12Core.dll.config"
    };

    [GeneratedRegex(@"\ASECTOR09_Data/(?:app\.info|boot\.config|globalgamemanagers(?:\.assets(?:\.resS)?)?|level\d+(?:\.resS|\.resource)?|sharedassets\d+\.assets(?:\.resS)?|sharedassets\d+\.resource|resources\.assets(?:\.resS)?|resources\.resource|ScriptingAssemblies\.json|RuntimeInitializeOnLoads\.json|data\.unity3d|Resources/(?:unity default resources|unity_builtin_extra|unity_builtin_extra\.resS)|Managed/(?:[A-Za-z0-9_.+-]+/)?[A-Za-z0-9 _+.-]+\.dll(?:\.config)?|Plugins/(?:x86_64/)?[a-zA-Z0-9_ .+-]+\.dll|il2cpp_data/(?:Metadata/global-metadata\.dat|Resources/[a-zA-Z0-9_.+-]+\.dat|etc/mono/.+\.config)|StreamingAssets/(?:Notices/[^/]+\.(?:txt|md)|aa/(?:[a-zA-Z0-9_.-]+/)*[a-zA-Z0-9_.-]+\.(?:bundle|hash|bin|json)))\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GameData();
    [GeneratedRegex(@"\AMonoBleedingEdge/(?:EmbedRuntime/(?:mono-2\.0-bdwgc|MonoPosixHelper)\.dll|etc/mono/(?:config|browscap\.ini|mconfig/config\.xml|(?:2\.0|4\.0|4\.5)/(?:DefaultWsdlHelpGenerator\.aspx|machine\.config|settings\.map|web\.config|Browsers/Compat\.browser)))\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Mono();
    [GeneratedRegex(@"\ACredits/[^/]+\.(?:md|txt)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Credits();
    [GeneratedRegex(@"(?:^|/)(?:\.|.*(?:donotship|development|debugsymbols|playerprefs|userdata|credentials|\.env|backup|secret|crashdump|password|privatekey|access[_-]?token|savegame|\.pdb))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex Forbidden();

    public static void CheckPath(string name)
    {
        Require(!Forbidden().IsMatch(name) && (Engine.Contains(name) || GameData().IsMatch(name) || Mono().IsMatch(name) || Credits().IsMatch(name)),
            $"Unexpected build file. Review it outside the release folder: {name}");
    }

    public static void CheckExport(string input, string version)
    {
        GameArchive.CheckLayout(input, Player);
        string data = Path.Combine(input, "SECTOR09_Data");
        Require(File.Exists(Path.Combine(data, "level0")) || File.Exists(Path.Combine(data, "data.unity3d")), "Missing first scene.");
        Require(File.Exists(Path.Combine(data, "Managed", "Assembly-CSharp.dll")) ||
            (File.Exists(Path.Combine(input, "GameAssembly.dll")) && File.Exists(Path.Combine(data, "il2cpp_data", "Metadata", "global-metadata.dat"))),
            "Missing compiled game assembly.");
        string info = Path.Combine(data, "app.info");
        Require(File.Exists(info) && File.ReadAllLines(info).Any(s => s.Trim() == "SECTOR 09"), "Unexpected Unity product.");
        var actual = FileVersionInfo.GetVersionInfo(Path.Combine(input, Player));
        Require(actual.ProductVersion == version || actual.ProductVersion == version + ".0", "The version must match the Unity player ProductVersion.");
        using var engine = File.OpenRead(Path.Combine(input, "UnityPlayer.dll"));
        using var pe = new PEReader(engine);
        Require(pe.PEHeaders.CoffHeader.Machine == Machine.Amd64 && pe.PEHeaders.CoffHeader.Characteristics.HasFlag(Characteristics.Dll),
            "UnityPlayer.dll must be a Windows x64 DLL.");
        string boot = File.ReadAllText(Path.Combine(data, "boot.config"));
        Require(!Regex.IsMatch(boot, @"(?im)^\s*(?:wait-for-managed-debugger|player-connection-debug|development|connect-profiler|profiler-enable|managed-debugger)\s*=\s*(?:1|true)\b"),
            "Development and profiler builds may not be published.");
        string credits = Path.Combine(input, "Credits");
        Require(Directory.Exists(credits) && Directory.EnumerateFiles(credits).Any(), "Missing Credits folder.");
        foreach (string file in new[] { "Legacy-LICENSE.txt", "Operations-Art.txt", "Barlow-Condensed-OFL.txt", "IBM-Plex-Sans-OFL.txt",
                     "Inter-LICENSE.txt", "Rifle-hands-license.txt", "Rifle-hands-source.md", "Infantry-source.md" })
            Require(File.Exists(Path.Combine(credits, file)), $"Missing credit: {file}");
    }

    // Scan text and typical binary string encodings. Never print a matching secret.
    [GeneratedRegex(@"(?:-----BEGIN (?:OPENSSH |EC |RSA |DSA |ENCRYPTED )?PRIVATE KEY-----|(?:\A|[^a-zA-Z0-9_])(?:gh[pousr]_[a-zA-Z0-9]{30,}|github_pat_[a-zA-Z0-9_]{40,}|sk-(?:proj-)?[a-zA-Z0-9_-]{30,}|xox[baprs]-[a-zA-Z0-9-]{20,}|AKIA[A-Z0-9]{16})|[A-Za-z]:[\\/]Users[\\/][^\\/\x00\s]{1,48}[\\/]|(?i:(?:api[_-]?key|access[_-]?token|client[_-]?secret|auth[_-]?token|password)[""']?\s*[:=]\s*[""']?[a-z0-9_+/.=-]{12,}))", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Sensitive();

    public static void Scan(ReadOnlySpan<byte> bytes, string name)
    {
        string text = Encoding.Latin1.GetString(bytes);
        // Look at both UTF-16LE alignments. Removing nulls can join unrelated binary strings.
        Require(!Sensitive().IsMatch(text) && (!text.Contains('\0') ||
            (!Sensitive().IsMatch(Encoding.Unicode.GetString(bytes)) && !Sensitive().IsMatch(Encoding.Unicode.GetString(bytes[1..])))),
            $"Possible credential or personal path in {name}. Review locally.");
    }
}
