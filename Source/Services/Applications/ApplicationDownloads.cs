using System;
using System.IO;
using System.Globalization;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace IpaDesktop
{
    /// <summary>Загружает IPA под текущей сессией ipatool в уникальный файл, исключая перезапись чужой копии.</summary>
    public sealed class ApplicationDownloads : IApplicationDownloads
    {
        readonly IAppToolClient tools;
        readonly string folder;
        readonly TimeProvider clock;
        readonly string rawCache;
        readonly Func<int> cacheGiB;
        readonly Func<State> nameSettings;
        volatile DownloadControl current;
        public bool CanPause => current?.CanPause == true;
        public bool Paused => current?.Paused == true;
        internal void CheckSize(long received, long total) => current?.CheckSize(folder, received, total);
        public void TogglePause() => current?.Toggle();

        public Action<string> Transfer { get; set; }
        public ApplicationDownloads(IAppToolClient tools, string folder, TimeProvider clock = null, string rawCache = null, Func<int> cacheGiB = null, Func<State> nameSettings = null)
        {
            this.tools = tools;
            this.folder = folder;
            this.clock = clock ?? TimeProvider.System;
            this.rawCache = rawCache;
            this.cacheGiB = cacheGiB;
            this.nameSettings = nameSettings;
            Transfer = delegate { };
        }

        public Task DownloadAsync(DownloadItem item, CancellationToken ct) => DownloadFileAsync(item, ct);

        public async Task<string> DownloadFileAsync(DownloadItem item, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!AppSetRules.ValidId(item.ID)) throw new IOException("Некорректный App Store ID.");
            if (item.VersionID != null && !AppSetRules.ValidId(item.VersionID))
                throw new IOException("Некорректный ID версии приложения.");

            var naming = nameSettings?.Invoke()?.Copy() ?? new State();
            using var workspace = new DownloadWorkspace(folder);
            string destination = Path.Combine(workspace.Folder, IpaFileName.Temporary(item));
            var arguments = DownloadArguments(item, destination);
            await RunDownloadAsync(arguments, destination, ct).ConfigureAwait(false);
            var details = await Task.Run(() => DownloadWorkspace.Validate(destination, item, ct), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return RenameDownload(destination, IpaFileName.Stem(item, details, naming));
        }

        string[] DownloadArguments(DownloadItem item, string destination)
        {
            var arguments = new List<string> { "download", "-i", item.ID, "--purchase", "-o", destination };
            int limit = Math.Clamp(cacheGiB?.Invoke() ?? IpaArchiveCache.DefaultGiB, 0, IpaArchiveCache.MaxGiB);
            if (limit > 0 && !string.IsNullOrEmpty(rawCache))
                arguments.AddRange(["--ipa-desktop-cache", rawCache, "--ipa-desktop-cache-gib", limit.ToString(CultureInfo.InvariantCulture)]);
            if (item.VersionID != null)
                arguments.AddRange(["--external-version-id", item.VersionID]);
            return arguments.ToArray();
        }

        async Task RunDownloadAsync(string[] arguments, string destination, CancellationToken ct)
        {
            using var monitor = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var control = new DownloadControl();
            current = control;
            var observing = ObserveAsync(destination + ".tmp", control, monitor.Token);
            try
            {
                await control.RunAsync(tools, arguments, destination, ct).ConfigureAwait(false);
            }
            finally
            {
                current = null;
                monitor.Cancel();
                try { await observing.ConfigureAwait(false); }
                catch (OperationCanceledException) when (monitor.IsCancellationRequested) { }
            }
        }

        string RenameDownload(string destination, string stem)
        {
            for (int copy = 1; copy <= 1000; copy++)
            {
                var suffix = copy == 1 ? "" : " (" + copy + ")";
                var path = Path.Combine(folder, stem + suffix + ".ipa");
                try
                {
                    File.Move(destination, path, overwrite: false);
                    return path;
                }
                catch (IOException) when (File.Exists(path)) { } // Another download already took this name.
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    break;
                }
            }
            string fallback = Path.Combine(folder, Path.GetFileName(destination));
            File.Move(destination, fallback, overwrite: false);
            return fallback;
        }

        /// <summary>Раз в секунду читает только размер нашего временного IPA; не сканирует папку и не читает тело файла.</summary>
        async Task ObserveAsync(string path, DownloadControl control, CancellationToken ct)
        {
            var meter = new FileTransferMeter();
            var start = clock.GetTimestamp();
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), clock, ct).ConfigureAwait(false);
                try
                {
                    var file = new FileInfo(path);
                    control.ObservePartial(file.Exists && file.Length > 0 && !File.Exists(path[..^4]));
                    if (file.Exists && !control.Paused) Transfer(meter.Sample(file.Length, clock.GetElapsedTime(start).TotalSeconds).Message);
                    else meter.Reset();
                }
                catch (IOException) { meter.Reset(); }
                catch (UnauthorizedAccessException) { meter.Reset(); }
            }
        }
    }
}
