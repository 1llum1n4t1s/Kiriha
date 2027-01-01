using System.Diagnostics;
using System.Threading.Channels;
using Kiriha.Models;
using SysEntry = System.IO.Enumeration.FileSystemEntry;

namespace Kiriha.Services;

internal delegate FileSystemEntry SearchEntryFactory(ref SysEntry entry);

internal sealed class RecursiveSearchRun
{
    internal RecursiveSearchRun(ChannelReader<FileSystemEntry> results, Task<bool> completion)
    {
        Results = results;
        Completion = completion;
    }

    public ChannelReader<FileSystemEntry> Results { get; }

    public Task<bool> Completion { get; }
}

internal static class RecursiveSearchWalker
{
    internal const int MaxResults = 1000;

    internal static int DefaultWorkerCount(string root)
        => NetworkAuthenticationError.GetShareRoot(root) is not null
            ? 2
            : Math.Clamp(Environment.ProcessorCount, 2, 8);

    internal static RecursiveSearchRun Start(
        string root,
        string query,
        bool showHidden,
        SearchEntryFactory factory,
        int? workerCount,
        CancellationToken token)
    {
        var channel = Channel.CreateUnbounded<FileSystemEntry>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        var completion = Task.Run(
            () => RunAsync(root, query, showHidden, factory,
                Math.Max(1, workerCount ?? DefaultWorkerCount(root)), channel.Writer, token),
            CancellationToken.None);

        _ = completion.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return new RecursiveSearchRun(channel.Reader, completion);
    }

    private sealed class State
    {
        public int PendingDirectories;

        public int Found;

        public int Truncated;

        private readonly Lock _rootGate = new();
        private long? _rootCheckedAt;
        private bool _uncheckedFailure;

        public void CheckRootAfterFailure(string root)
        {
            lock (_rootGate)
            {
                if (_rootCheckedAt is { } at && Stopwatch.GetElapsedTime(at) < RootCheckInterval)
                {
                    _uncheckedFailure = true;
                    return;
                }

                CheckRoot(root);
            }
        }

        public void CheckRootAtEnd(string root)
        {
            lock (_rootGate)
            {
                if (_uncheckedFailure) CheckRoot(root);
            }
        }

        private void CheckRoot(string root)
        {
            EnsureRootExists(root);
            _rootCheckedAt = Stopwatch.GetTimestamp();
            _uncheckedFailure = false;
        }
    }

    private static readonly TimeSpan RootCheckInterval = TimeSpan.FromMilliseconds(500);

    private static void EnsureRootExists(string root)
    {
        try
        {
            if (!NetworkAuthenticationError.DirectoryExists(root))
            {
                throw new DirectoryNotFoundException(root);
            }
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordDenial(root, ex))
        {
            throw;
        }
    }

    private static async Task<bool> RunAsync(
        string root,
        string query,
        bool showHidden,
        SearchEntryFactory factory,
        int workerCount,
        ChannelWriter<FileSystemEntry> output,
        CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var state = new State { PendingDirectories = 1 };
        try
        {
            EnsureRootExists(root);

            var directories = Channel.CreateUnbounded<string>();
            directories.Writer.TryWrite(root);

            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = showHidden ? FileAttributes.System : FileAttributes.Hidden | FileAttributes.System,
            };

            var workers = new Task[workerCount];
            for (var i = 0; i < workers.Length; i++)
            {
                workers[i] = Task.Run(
                    () => WorkAsync(root, directories, state, query, factory, options, output, stop),
                    CancellationToken.None);
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            state.CheckRootAtEnd(root);
            output.TryComplete();
            return Volatile.Read(ref state.Truncated) == 1;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && Volatile.Read(ref state.Truncated) == 1)
        {
            output.TryComplete();
            return true;
        }
        catch (Exception ex)
        {
            output.TryComplete(ex);
            throw;
        }
    }

    private static async Task WorkAsync(
        string root,
        Channel<string> directories,
        State state,
        string query,
        SearchEntryFactory factory,
        EnumerationOptions options,
        ChannelWriter<FileSystemEntry> output,
        CancellationTokenSource stop)
    {
        var stopToken = stop.Token;
        await foreach (var directory in directories.Reader.ReadAllAsync(stopToken).ConfigureAwait(false))
        {
            try
            {
                ScanDirectory(root, directory, directories.Writer, state, query, factory, options, output, stop);
            }
            finally
            {
                if (Interlocked.Decrement(ref state.PendingDirectories) == 0)
                {
                    directories.Writer.TryComplete();
                }
            }
        }
    }

    private static void ScanDirectory(
        string root,
        string directory,
        ChannelWriter<string> directories,
        State state,
        string query,
        SearchEntryFactory factory,
        EnumerationOptions options,
        ChannelWriter<FileSystemEntry> output,
        CancellationTokenSource stop)
    {
        var stopToken = stop.Token;
        var matcher = new SearchNameMatcher(query);
        try
        {
            var entries = new System.IO.Enumeration.FileSystemEnumerable<(FileSystemEntry? Hit, string? Child)>(
                directory,
                (ref SysEntry e) =>
                {
                    var child = IsTraversableDirectory(ref e) ? e.ToFullPath() : null;
                    var hit = matcher.IsMatch(e.FileName) ? factory(ref e) : null;
                    return (hit, child);
                },
                options)
            {
                ShouldIncludePredicate = (ref SysEntry e) =>
                {
                    stopToken.ThrowIfCancellationRequested();
                    return IsTraversableDirectory(ref e) || matcher.IsMatch(e.FileName);
                },
            };

            foreach (var (hit, child) in entries)
            {
                if (child is not null)
                {
                    Interlocked.Increment(ref state.PendingDirectories);
                    directories.TryWrite(child);
                }

                if (hit is null)
                {
                    continue;
                }

                if (Interlocked.Increment(ref state.Found) > MaxResults)
                {
                    Volatile.Write(ref state.Truncated, 1);
                    stop.Cancel();
                    return;
                }

                output.TryWrite(hit);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
        {
            stop.Cancel();
            NetworkAuthenticationError.RecordDenial(directory, ex);
            throw;
        }
        catch (IOException ex) when (NetworkAuthenticationError.IsDisconnection(ex))
        {
            stop.Cancel();
            throw;
        }
        catch (IOException)
        {
            try
            {
                state.CheckRootAfterFailure(root);
            }
            catch
            {
                stop.Cancel();
                throw;
            }
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static bool IsTraversableDirectory(ref SysEntry e)
        => e.IsDirectory && !DirectoryLink.IsLink(ref e);
}
