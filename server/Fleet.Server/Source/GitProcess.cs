using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Fleet.Server.Source;

internal sealed class GitProcess
{
    public async Task<byte[]> RunAsync(
        string repository,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        long maxOutputBytes = 16 * 1024 * 1024,
        TimeSpan? timeout = null)
    {
        using var process = new Process { StartInfo = StartInfo(repository, arguments, redirectInput: false) };
        process.Start();
        await using var output = new MemoryStream();
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        var stdout = CopyBoundedAsync(process.StandardOutput.BaseStream, output, maxOutputBytes, timeoutSource.Token);
        var stderr = DrainBoundedAsync(process.StandardError.BaseStream, 512, timeoutSource.Token);
        try
        {
            var exited = process.WaitForExitAsync(timeoutSource.Token);
            var first = await Task.WhenAny(stdout, exited);
            await first;
            await Task.WhenAll(stdout, stderr, exited);
        }
        catch (OperationCanceledException)
        {
            await TerminateAsync(process, stdout, stderr);
            if (cancellationToken.IsCancellationRequested) throw;
            throw new GitSourceException($"git {CommandName(arguments)} exceeded its time limit.");
        }
        catch
        {
            await TerminateAsync(process, stdout, stderr);
            throw;
        }
        if (process.ExitCode != 0)
            throw new GitSourceException($"git {CommandName(arguments)} failed with exit code {process.ExitCode}.");
        return output.ToArray();
    }

    /// <summary>
    /// A <c>git cat-file --batch</c> reader with the same environment as <see cref="RunAsync"/>. The process starts at the first read,
    /// and <paramref name="timeout"/> limits each read, as it limits each command run by <see cref="RunAsync"/>.
    /// </summary>
    public GitBlobBatch StartBlobBatch(string repository, IReadOnlyList<string> arguments, TimeSpan timeout) =>
        new(StartInfo(repository, arguments, redirectInput: true), CommandName(arguments), timeout);

    private static ProcessStartInfo StartInfo(string repository, IReadOnlyList<string> arguments, bool redirectInput)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repository,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var key in start.Environment.Keys.Where(x => x.StartsWith("GIT_", StringComparison.Ordinal)).ToArray())
            start.Environment.Remove(key);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_ASKPASS"] = "";
        start.Environment["GIT_SSH_COMMAND"] = "ssh -oBatchMode=yes";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        return start;
    }

    private static async Task CopyBoundedAsync(Stream source, Stream destination, long limit, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) != 0)
        {
            total += read;
            if (total > limit) throw new GitSourceException("git output exceeded its configured byte limit.");
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    internal static async Task DrainBoundedAsync(Stream source, int retainedBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Max(1, retainedBytes)];
        while (await source.ReadAsync(buffer, cancellationToken) != 0) { }
    }

    internal static async Task TerminateAsync(Process process, params Task[] readers)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { }
        try { await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (Exception) { }
    }

    private static string CommandName(IReadOnlyList<string> arguments)
    {
        var index = 0;
        while (index + 1 < arguments.Count && arguments[index] == "-c") index += 2;
        return index < arguments.Count ? arguments[index] : "command";
    }
}

/// <summary>
/// One <c>git cat-file --batch</c> process that serves every blob of a scan, instead of one <c>git cat-file blob</c> process per file.
/// A read writes an object id and reads back <c>&lt;oid&gt; &lt;type&gt; &lt;size&gt;</c> and the bytes. Any failure, timeout or
/// cancellation kills the process, and every later read fails.
/// </summary>
internal sealed class GitBlobBatch(ProcessStartInfo start, string commandName, TimeSpan timeout) : IAsyncDisposable
{
    // "<64 hex digits> blob <19 digits>" is 90 bytes.
    private const int MaxHeaderBytes = 256;
    private readonly byte[] _buffer = new byte[81920];
    private readonly CancellationTokenSource _stopStderr = new();
    private Process? _process;
    private Task _stderr = Task.CompletedTask;
    private int _position;
    private int _length;
    private bool _failed;

    public async Task<byte[]> ReadBlobAsync(string objectId, long maxBytes, CancellationToken cancellationToken)
    {
        if (_failed) throw new GitSourceException($"git {commandName} stopped after an earlier failure.");
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var token = timeoutSource.Token;
        try
        {
            var process = Start();
            await process.StandardInput.BaseStream.WriteAsync(Encoding.ASCII.GetBytes(objectId + "\n"), token);
            await process.StandardInput.BaseStream.FlushAsync(token);
            // A missing object answers "<oid> missing" and an ambiguous one "<oid> ambiguous": both fail like any other type.
            var header = (await ReadHeaderAsync(process, token)).Split(' ');
            if (header.Length != 3 || header[0] != objectId || header[1] != "blob")
                throw new GitSourceException($"git {commandName} did not return the requested blob.");
            if (!long.TryParse(header[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
                throw new GitSourceException($"git {commandName} returned an invalid size.");
            // Checked before any content byte is read, whatever size the header claims.
            if (size > maxBytes) throw new GitSourceException("git output exceeded its configured byte limit.");
            var content = new byte[size];
            await ReadExactlyAsync(process, content, token);
            var terminator = new byte[1];
            await ReadExactlyAsync(process, terminator, token);
            if (terminator[0] != (byte)'\n') throw new GitSourceException($"git {commandName} returned a malformed object.");
            return content;
        }
        catch (OperationCanceledException)
        {
            await FailAsync();
            if (cancellationToken.IsCancellationRequested) throw;
            throw new GitSourceException($"git {commandName} exceeded its time limit.");
        }
        catch
        {
            await FailAsync();
            throw;
        }
    }

    /// <summary>Closes standard input so git exits, and kills it if it has not exited within five seconds. Never throws.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_process is { } process && !_failed)
        {
            try
            {
                process.StandardInput.Close();
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception) { }
            await GitProcess.TerminateAsync(process, _stderr);
        }
        _process?.Dispose();
        _stopStderr.Cancel();
        _stopStderr.Dispose();
    }

    private Process Start()
    {
        if (_process is not null) return _process;
        var process = new Process { StartInfo = start };
        process.Start();
        _process = process;
        _stderr = GitProcess.DrainBoundedAsync(process.StandardError.BaseStream, 512, _stopStderr.Token);
        return process;
    }

    private async Task FailAsync()
    {
        _failed = true;
        if (_process is not null) await GitProcess.TerminateAsync(_process, _stderr);
    }

    private async Task<string> ReadHeaderAsync(Process process, CancellationToken cancellationToken)
    {
        var header = new List<byte>();
        while (true)
        {
            if (_position == _length) await FillAsync(process, cancellationToken);
            var next = _buffer[_position++];
            if (next == (byte)'\n') return Encoding.ASCII.GetString(header.ToArray());
            if (header.Count == MaxHeaderBytes || next is < 0x20 or > 0x7e)
                throw new GitSourceException($"git {commandName} returned a malformed header.");
            header.Add(next);
        }
    }

    private async Task ReadExactlyAsync(Process process, byte[] destination, CancellationToken cancellationToken)
    {
        var written = 0;
        while (written < destination.Length)
        {
            if (_position == _length) await FillAsync(process, cancellationToken);
            var count = Math.Min(_length - _position, destination.Length - written);
            _buffer.AsSpan(_position, count).CopyTo(destination.AsSpan(written));
            _position += count;
            written += count;
        }
    }

    private async Task FillAsync(Process process, CancellationToken cancellationToken)
    {
        _position = 0;
        _length = await process.StandardOutput.BaseStream.ReadAsync(_buffer, cancellationToken);
        if (_length == 0) throw new GitSourceException($"git {commandName} ended before it answered.");
    }
}

public sealed class GitSourceException(string message) : Exception(message);
