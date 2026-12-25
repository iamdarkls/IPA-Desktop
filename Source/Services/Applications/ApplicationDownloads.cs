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
            Directory.CreateDirectory(folder);
            string destination = Path.Combine(folder, IpaFileName.Temporary(item));
            var arguments = DownloadArguments(item, destination);
            await RunDownloadAsync(arguments, destination, ct).ConfigureAwait(false);
            if (!File.Exists(destination)) return destination;

            var details = IpaMetadata.ReadDetails(destination);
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
            var observing = ObserveAsync(destination + ".tmp", monitor.Token);
            try
            {
                ToolResponse.Ensure(await tools.RunAsync(arguments, ct, true).ConfigureAwait(false));
            }
            finally
            {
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
                    return destination; // The downloaded IPA remains usable under its original name.
                }
            }
            return destination;
        }

        /// <summary>Раз в секунду читает только размер нашего временного IPA; не сканирует папку и не читает тело файла.</summary>
        async Task ObserveAsync(string path, CancellationToken ct)
        {
            var meter = new FileTransferMeter();
            var start = clock.GetTimestamp();
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), clock, ct).ConfigureAwait(false);
                try
                {
                    var file = new FileInfo(path);
                    if (file.Exists) Transfer(meter.Sample(file.Length, clock.GetElapsedTime(start).TotalSeconds).Message);
                    else meter.Reset();
                }
                catch (IOException) { meter.Reset(); }
                catch (UnauthorizedAccessException) { meter.Reset(); }
            }
        }
    }
}
