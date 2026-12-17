using System.Security.Cryptography;
using static Sector09.Contract;

namespace Sector09.Distribution;

internal sealed class SplitZipStream(string directory, string version, long limit) : Stream
{
    private readonly IncrementalHash archive = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly IncrementalHash part = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly List<AssetPart> parts = [];
    private FileStream? output;
    private long length;
    private bool sealedStream;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => !sealedStream;
    public override long Length => length;
    public override long Position { get => length; set => throw new NotSupportedException(); }
    public override void Flush() => output?.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> remaining)
    {
        Require(!sealedStream && limit is > 0 and <= PartBytes && length + remaining.Length <= MaxArchiveBytes, "Archive limit exceeded.");
        while (!remaining.IsEmpty)
        {
            output ??= new FileStream(Path.Combine(directory, PartName(version, parts.Count + 1)), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 262144, FileOptions.SequentialScan);
            int count = (int)Math.Min(limit - output.Position, remaining.Length);
            var slice = remaining[..count];
            output.Write(slice);
            archive.AppendData(slice);
            part.AppendData(slice);
            length += count;
            remaining = remaining[count..];
            if (output.Position == limit) ClosePart();
        }
    }

    private void ClosePart()
    {
        if (output == null) return;
        output.Flush(true);
        parts.Add(new(Path.GetFileName(output.Name), output.Position, Hex(part.GetHashAndReset())));
        output.Dispose();
        output = null;
    }

    public (string Digest, AssetPart[] Parts) Seal()
    {
        Require(!sealedStream, "Archive already complete.");
        ClosePart();
        sealedStream = true;
        return (Hex(archive.GetHashAndReset()), parts.ToArray());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            output?.Dispose();
            archive.Dispose();
            part.Dispose();
        }
        base.Dispose(disposing);
    }
}
