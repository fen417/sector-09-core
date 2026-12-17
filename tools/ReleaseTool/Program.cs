using Sector09;
using Sector09.Distribution;

try
{
    if (args is ["scan", .. var files] && files.Length > 0)
    {
        byte[] buffer = new byte[1024 * 1024 + 512];
        foreach (string path in files)
        {
            using var stream = File.OpenRead(path);
            int carry = 0, count;
            while ((count = stream.Read(buffer, carry, buffer.Length - carry)) > 0)
            {
                BuildPolicy.Scan(buffer.AsSpan(0, carry + count), Path.GetFileName(path));
                int next = Math.Min(512, carry + count);
                Buffer.BlockCopy(buffer, carry + count - next, buffer, 0, next);
                carry = next;
            }
        }
        Console.WriteLine($"{files.Length} files checked for known sensitive strings.");
        return 0;
    }
    if (args is ["manifest", var json])
    {
        Contract.Read(File.ReadAllBytes(json));
        Console.WriteLine("Valid SECTOR 09 manifest.");
        return 0;
    }
    if (args is ["notes", var notes])
    {
        Contract.Require(new FileInfo(notes).Length is > 0 and <= 10000, "Please use concise public release notes.");
        BuildPolicy.Scan(File.ReadAllBytes(notes), "release notes");
        Console.WriteLine("No known credential patterns in notes.");
        return 0;
    }
    var (game, directory) = args switch
    {
        ["pack", var input, var version, var output] => (Packager.Pack(input, output, version), Path.Combine(output, "assets")),
        ["verify", var assets] => (Packager.Verify(assets), assets),
        _ => throw new ArgumentException("Usage: pack <Windows export> <X.Y.Z> <new folder> | verify <assets> | manifest <json> | notes <file> | scan <files...>")
    };
    Console.WriteLine($"{Contract.TagPrefix}{game.Version} | {game.Exe} | {game.FileCount} files | {game.InstalledBytes} installed bytes");
    Console.WriteLine($"{game.Parts.Length} parts | {game.ArchiveBytes} archive bytes | SHA256 {game.ArchiveSha256}");
    Console.WriteLine($"Manifest SHA256 {await Contract.HashFileAsync(Path.Combine(directory, Contract.ManifestName))}");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine("Blocked: " + error.Message);
    return 1;
}
