using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace IpaDesktop;

/// <summary>A partial single stream belongs only to this request. Resume requires a user action.</summary>
internal sealed class DownloadControl
{
    readonly System.Threading.Lock gate = new();
    CancellationTokenSource attempt;
    TaskCompletionSource resume;
    bool partial;
    bool checkedSize;
    bool complete;
    IOException spaceError;

    internal void CheckSize(string folder, long received, long total)
    {
        if (total <= 0) return;
        lock (gate)
        {
            if (attempt == null) return;
            if (received >= total)
            {
                complete = true;
                partial = false;
            }
            if (checkedSize) return;
            checkedSize = true;
            try { DownloadWorkspace.EnsureSpace(folder, total, received); }
            catch (IOException error)
            {
                spaceError = error;
                attempt.Cancel();
            }
        }
    }
    public bool CanPause { get { lock (gate) return partial || resume != null; } }
    public bool Paused { get { lock (gate) return resume != null; } }

    public void ObservePartial(bool available)
    {
        lock (gate) partial = attempt != null && available && !complete;
    }

    public void Toggle()
    {
        lock (gate)
        {
            if (resume != null) resume.TrySetResult();
            else if (partial && attempt != null)
            {
                resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
                attempt.Cancel();
            }
        }
    }

    public async Task RunAsync(IAppToolClient tools, string[] arguments, string destination, CancellationToken ct)
    {
        while (true)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (gate) attempt = stop;
            try
            {
                ToolResponse.Ensure(await tools.RunAsync(arguments, stop.Token, true).ConfigureAwait(false));
                return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && spaceError != null)
            {
                throw spaceError;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && Paused)
            {
                Task pending;
                lock (gate) pending = resume.Task;
                await pending.WaitAsync(ct).ConfigureAwait(false);
                var file = new FileInfo(destination + ".tmp");
                if (!file.Exists || file.Length == 0 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Файл докачки IPA недоступен.");
                arguments = Array.FindAll(arguments, option => option != "--purchase");
            }
            finally
            {
                lock (gate)
                {
                    attempt = null;
                    checkedSize = complete = false;
                    partial = false;
                    resume = null;
                }
            }
        }
    }
}
