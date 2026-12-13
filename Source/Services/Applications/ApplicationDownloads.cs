using System;
using System.IO;
using System.Linq;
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
            this.clock=clock??TimeProvider.System;
            this.rawCache = rawCache;
            this.cacheGiB = cacheGiB;
            this.nameSettings = nameSettings;
            Transfer = delegate { };
        }
        /// <summary>Запускает скачивание с получением лицензии и отдельным назначением для каждого запроса.</summary>
        public Task DownloadAsync(DownloadItem item, CancellationToken ct) => DownloadFileAsync(item,ct);
        public async Task<string> DownloadFileAsync(DownloadItem item, CancellationToken ct)
        {
            if (!AppSetStore.ValidId(item.ID)) throw new IOException("Некорректный App Store ID.");
            var naming = nameSettings?.Invoke()?.Copy() ?? new State();
            Directory.CreateDirectory(folder);
            // A new destination for every request: never reuse another account's IPA.
            string title = FileComponent(item.Name, 48) ?? "App";
            string destination = Path.Combine(folder, title + "-" + item.ID + "-" + Guid.NewGuid().ToString("N") + ".ipa");
            var arguments = new List<string>
            {
                "download", "-i", item.ID, "--purchase", "-o", destination
            };
            int limit = Math.Clamp(cacheGiB?.Invoke() ?? IpaArchiveCache.DefaultGiB, 0, IpaArchiveCache.MaxGiB);
            if (limit > 0 && !String.IsNullOrEmpty(rawCache))
                arguments.AddRange(new[] { "--ipa-desktop-cache", rawCache, "--ipa-desktop-cache-gib", limit.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            if (item.VersionID != null) arguments.AddRange(new[]
            {
                "--external-version-id", item.VersionID
            });
            using (var monitor = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var observing = ObserveAsync(destination + ".tmp", monitor.Token);
                try { ToolResponse.Ensure(await tools.RunAsync(arguments.ToArray(), ct, true)); }
                finally
                {
                    monitor.Cancel();
                    try { await observing.ConfigureAwait(false); } catch (OperationCanceledException) when(monitor.IsCancellationRequested) { }
                }
            }
            return File.Exists(destination) ? FinalizeName(destination, item, naming) : destination;
        }

        static string FileComponent(string text, int limit)
        {
            if (String.IsNullOrWhiteSpace(text)) return null;
            const string forbidden = "<>:\"/\\|?*";
            var cleaned = new string(text.Where(c => !Char.IsControl(c) && !forbidden.Contains(c))
                .Take(limit).ToArray()).Trim().Trim('.');
            return cleaned.Length == 0 ? null : cleaned;
        }

        string FinalizeName(string destination, DownloadItem item, State naming)
        {
            var details = IpaMetadata.ReadDetails(destination);
            var parts = new List<string> { FileComponent(details.AppName, 64) ?? FileComponent(item.Name, 64) ?? "App" };
            if (naming.IpaNameVersion && FileComponent(details.Version, 20) is string version) parts.Add(version);
            if (naming.IpaNameMinimumOS && FileComponent(details.MinimumOS, 12) is string minimum) parts.Add("iOS " + minimum + "+");
            if (naming.IpaNameAppId) parts.Add(item.ID);

            var stem = String.Join(" — ", parts);
            var firstSegment = stem.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (firstSegment is "CON" or "PRN" or "AUX" or "NUL" ||
                (firstSegment.Length == 4 && (firstSegment.StartsWith("COM", StringComparison.Ordinal) ||
                 firstSegment.StartsWith("LPT", StringComparison.Ordinal)) && Char.IsDigit(firstSegment[3])))
                stem = "_" + stem;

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
            var meter = new FileTransferMeter(); var start = clock.GetTimestamp();
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1),clock, ct).ConfigureAwait(false);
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
