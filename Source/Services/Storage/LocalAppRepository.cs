using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.IO.Compression;

namespace IpaDesktop
{
    /// <summary>Импорт, просмотр и удаление локальных IPA с проверкой путей и кэшем метаданных.</summary>
    public sealed class LocalAppRepository : ILocalApps
    {
        static readonly StringComparer PathComparer = RuntimePlatform.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        readonly string folder;
        readonly object gate = new object();
        internal sealed record Entry(long Bytes, long Modified, IpaDetails Details);
        readonly string cacheFile;
        Dictionary<string, Entry> metadataCache;
        public LocalAppRepository(string folder, string dataRoot = null)
        {
            this.folder = Path.GetFullPath(folder);
            if (dataRoot != null) cacheFile = Path.Combine(dataRoot, "ipa-metadata-v1.json");
        }

        Dictionary<string, Entry> ReadCache()
        {
            try
            {
                if (cacheFile != null && File.Exists(cacheFile) && new FileInfo(cacheFile).Length <= 8000000)
                {
                    var entries = JsonCodec.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(cacheFile));
                    if (entries != null && entries.Values.All(e => e?.Details != null))
                    {
                        foreach (var entry in entries.Values) entry.Details.Account = null;
                        return entries;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
            return new();
        }

        void WriteCache()
        {
            if (cacheFile == null) return;
            try
            {
                var json = JsonCodec.Serialize(metadataCache);
                if (Encoding.UTF8.GetByteCount(json) <= 8000000) AtomicFile.WriteUtf8(cacheFile, json);
                else File.Delete(cacheFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        /// <summary>Сканирует IPA вне UI-потока, обновляя кэш только для изменившихся файлов.</summary>
        public Task<List<LocalRow>> ListAsync(CancellationToken cancellation = default)
        {
            return Task.Run(delegate
            {
                cancellation.ThrowIfCancellationRequested();
                lock (gate)
                {
                metadataCache ??= ReadCache();
                bool changed = false;
                var rows = new List<LocalRow>();
                foreach (var path in Directory.GetFiles(folder, "*.ipa"))
                {
                    cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        var file = new FileInfo(path);
                        if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (!metadataCache.TryGetValue(path, out var cached) || cached.Bytes != file.Length ||
                            cached.Modified != file.LastWriteTimeUtc.Ticks)
                        {
                            cached = new Entry(file.Length, file.LastWriteTimeUtc.Ticks, IpaMetadata.ReadDetails(path));
                            metadataCache[path] = cached;
                            changed = true;
                        }
                        var metadata = cached.Details;
                        metadata.Account ??= IpaMetadata.ReadAccount(path);
                        rows.Add(new LocalRow { Name = file.Name, Size = StorageAnalysis.Bytes(file.Length), Bytes = file.Length, Path = file.FullName, AppleAccount = metadata.Account, AppStoreID = metadata.AppStoreID, ExternalVersionID = metadata.ExternalVersionID, BundleID = metadata.BundleID, AppName = metadata.AppName, Version = metadata.Version, Build = metadata.Build, MinimumOS = metadata.MinimumOS, Platforms = metadata.Platforms == null ? null : (string[])metadata.Platforms.Clone() });
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                }
                StorageAnalysis.Mark(rows);
                var present = new HashSet<string>(rows.Select(x => x.Path), StringComparer.Ordinal);
                foreach (var missing in metadataCache.Keys.Where(x => !present.Contains(x)).ToArray())
                {
                    metadataCache.Remove(missing);
                    changed = true;
                }
                if (changed) WriteCache();
                return rows.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                }
            }, cancellation);
        }
        /// <summary>Копирует выбранные IPA в рабочую папку без перезаписи существующих файлов.</summary>
        public Task ImportAsync(IEnumerable<string> paths, CancellationToken ct)
        {
            return Task.Run(async delegate
            {
                foreach (var path in paths)
                {
                    ct.ThrowIfCancellationRequested();
                    var target = Path.Combine(folder, Path.GetFileName(path));
                    if (PathComparer.Equals(Path.GetFullPath(path), Path.GetFullPath(target))) continue;
                    if (File.Exists(target)) throw new IOException("Файл уже существует: " + Path.GetFileName(path));
                    await AtomicFile.CopyAsync(path, target, ct).ConfigureAwait(false);
                }
            }, ct);
        }
        /// <summary>Разрешает удаление только IPA из рабочей папки; символические ссылки не принимаются.</summary>
        public void Delete(string file)
        {
            var path = Path.GetFullPath(file);
            if (!PathComparer.Equals(Path.GetDirectoryName(path), folder) || !String.Equals(Path.GetExtension(path), ".ipa", StringComparison.OrdinalIgnoreCase)) throw new IOException("Файл не относится к папке IPA.");
            if (!File.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Удаление ссылок не поддерживается.");
            RuntimePlatform.Trash(path);
        }
    }
}
