using System.IO;
using Journal.Client;
using Journal.Data;

namespace Journal.Client.Tests;

public class DownloadTests
{
    private static string NewDirectory()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "download-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Fact]
    public async Task Deadline_cancels_a_stalled_copy_after_a_partial_write()
    {
        var directory = NewDirectory(); var destination = Path.Combine(directory, "existing.bin");
        byte[] previous = [10, 20, 30]; await File.WriteAllBytesAsync(destination, previous);
        var body = new WaitingBody();
        using var data = new ClientDatabase();
        var download = data.Journal.WriteFile(body, destination, TimeSpan.FromMilliseconds(500));
        try
        {
            await body.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<TimeoutException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("Время сохранения файла истекло", error.Message);
            Assert.True(body.ReadWasCancelled);
            Assert.Equal(previous, await File.ReadAllBytesAsync(destination));
            Assert.Equal(destination, Assert.Single(Directory.GetFiles(directory)));
        }
        finally { await ReleasePending(download, body); }
    }

    [Fact] public async Task Caller_cancellation_keeps_the_old_file_and_removes_the_partial_file()
    {
        var directory = NewDirectory(); var destination = Path.Combine(directory, "existing.bin");
        byte[] previous = [10, 20, 30]; await File.WriteAllBytesAsync(destination, previous);
        var body = new WaitingBody();
        using var data = new ClientDatabase();
        using var cancellation = new CancellationTokenSource();
        var download = data.Journal.WriteFile(body, destination, TimeSpan.FromSeconds(30), cancellation.Token);
        try
        {
            await body.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(body.ReadWasCancelled);
            Assert.Equal(previous, await File.ReadAllBytesAsync(destination));
            Assert.Equal(destination, Assert.Single(Directory.GetFiles(directory)));
        }
        finally { await ReleasePending(download, body); }
    }

    [Theory][InlineData(220)][InlineData(255)]
    public async Task Long_valid_destination_names_do_not_lengthen_the_temporary_name(int length)
    {
        var directory = NewDirectory(); var name = new string('x', length - 4) + ".pdf";
        var destination = Path.Combine(directory, name);
        await File.WriteAllBytesAsync(destination, [9]);
        byte[] bytes = [1, 2, 3, 4];
        await using var input = new MemoryStream(bytes);
        using var data = new ClientDatabase();
        await data.Journal.WriteFile(input, destination, TimeSpan.FromSeconds(5));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
        Assert.Equal(destination, Assert.Single(Directory.GetFiles(directory)));
        Assert.Equal(name, Path.GetFileName(destination));
    }

    [Fact] public void Local_open_names_preserve_extensions_without_exceeding_the_component_limit()
    {
        foreach (var original in new[] { new string('x', 251) + ".pdf", "archive.tar.gz", new string('x', 255), "." + new string('x', 254) })
        {
            var name = DocumentEditorWindow.OpenFileName(original);
            Assert.InRange(name.Length, 1, 255);
            Assert.Equal(Path.GetExtension(original), Path.GetExtension(name));
            File.WriteAllBytes(Path.Combine(NewDirectory(), name), [1]);
        }
        Assert.Equal("file.pdf", DocumentEditorWindow.OpenFileName(new string('x', 251) + ".pdf"));
    }

    private static async Task ReleasePending(Task download, WaitingBody body)
    {
        // Release the fake stream even if a regression made the timeout assertion fail.
        body.Release();
        try { await download.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
    }

    private sealed class WaitingBody : Stream
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool sentPrefix;
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ReadWasCancelled { get; private set; }
        public void Release() => release.TrySetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sentPrefix) { sentPrefix = true; buffer.Span[0] = 1; return 1; }
            Waiting.TrySetResult();
            try { await release.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { ReadWasCancelled = cancellationToken.IsCancellationRequested; throw; }
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
