using Microsoft.EntityFrameworkCore;

namespace Fleet.Server.Persistence;

/// <summary>
/// The bytes of one stored Bundle, read on demand in chunks of at most <see cref="ChunkSize"/> bytes. Each chunk is one short
/// query, so a download holds at most one chunk in memory and no database connection while the client reads slowly. Nothing is
/// read until the first <c>Read</c>, so a conditional request answered with 304 costs no content query. The stream must be read
/// within the request scope that owns its <see cref="FleetDbContext"/>.
/// </summary>
public sealed class BundleContentStream(FleetDbContext db, string digest, long length) : Stream
{
    public const int ChunkSize = 1024 * 1024;

    private byte[] chunk = [];
    private long chunkStart;
    private long position;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => position;
        set => position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (position >= length || buffer.IsEmpty) return 0;
        if (!Buffered()) Accept(Query().SingleOrDefault());
        return CopyTo(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (position >= length || buffer.IsEmpty) return 0;
        if (!Buffered()) Accept(await Query().SingleOrDefaultAsync(cancellationToken));
        return CopyTo(buffer.Span);
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => position + offset,
        SeekOrigin.End => length + offset,
        _ => throw new ArgumentOutOfRangeException(nameof(origin))
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private bool Buffered() => position >= chunkStart && position < chunkStart + chunk.Length;

    // PostgreSQL substring positions start at 1. Bundles are at most 16 MiB, so both values fit an int.
    private IQueryable<byte[]> Query()
    {
        var from = checked((int)position + 1);
        var count = (int)Math.Min(ChunkSize, length - position);
        return db.Database.SqlQuery<byte[]>(
            $"SELECT substring(\"Content\" FROM {from} FOR {count}) AS \"Value\" FROM bundles WHERE \"Digest\" = {digest}");
    }

    // A Bundle deleted, or shorter than its recorded size, during a download fails the read, so the client sees a truncated
    // response instead of a short body that looks complete.
    private void Accept(byte[]? read)
    {
        if (read is null || read.Length == 0) throw new IOException("Bundle content is no longer available.");
        chunk = read;
        chunkStart = position;
    }

    private int CopyTo(Span<byte> buffer)
    {
        var available = chunk.AsSpan((int)(position - chunkStart));
        var copied = (int)Math.Min(Math.Min(available.Length, buffer.Length), length - position);
        available[..copied].CopyTo(buffer);
        position += copied;
        return copied;
    }
}
