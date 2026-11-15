namespace Journal.Data;

// No ZIP parsing here: bound the input consumed by the runtime before it can materialize the directory.
internal sealed class BackupReadStream(Stream source, CancellationToken cancellationToken) : Stream
{
    static BackupReadStream()
    {
        // shortcut: the bound relies on .NET 10's incremental ZIP reader; revalidate allocations before a runtime-major upgrade.
        if (typeof(System.IO.Compression.ZipArchive).Assembly.GetName().Version?.Major != 10)
            throw new NotSupportedException("Для безопасного чтения копии требуется проверенная реализация ZIP .NET 10.");
    }

    internal const int MaxMetadataBytes = 16 * 1024 * 1024;
    private long remaining = MaxMetadataBytes;
    internal long MetadataBytesRead { get; private set; }

    internal void MetadataComplete() => remaining = -1;
    public override bool CanRead => source.CanRead;
    public override bool CanSeek => source.CanSeek;
    public override bool CanWrite => false;
    public override long Length => source.Length;
    public override long Position { get => source.Position; set { cancellationToken.ThrowIfCancellationRequested(); source.Position = value; } }

    public override int Read(Span<byte> buffer)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (remaining == 0) throw new InvalidDataException("Превышен лимит чтения метаданных ZIP (16 МиБ); каталог не загружался целиком.");
        var read = source.Read(remaining < 0 ? buffer : buffer[..(int)Math.Min(buffer.Length, remaining)]);
        if (remaining >= 0) { remaining -= read; MetadataBytesRead += read; }
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int ReadByte()
    {
        Span<byte> value = stackalloc byte[1];
        return Read(value) == 0 ? -1 : value[0];
    }
    public override long Seek(long offset, SeekOrigin origin) { cancellationToken.ThrowIfCancellationRequested(); return source.Seek(offset, origin); }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    // The caller owns the source; ZipArchive may dispose this wrapper, never its file lease.
}
