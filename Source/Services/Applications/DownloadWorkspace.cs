using System;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using System.Linq;
using System.Threading;

namespace IpaDesktop;

/// <summary>Only a checked archive can leave this private, per-request directory.</summary>
internal sealed class DownloadWorkspace : IDisposable
{
    const string Prefix = ".ipa-job-";
    const string Marker = ".active";
    readonly FileStream lease;
    public string Folder { get; }

    public DownloadWorkspace(string root)
    {
        Directory.CreateDirectory(root);
        EnsureSpace(root);
        Folder = Path.Combine(root, Prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        lease = new FileStream(Path.Combine(Folder, Marker), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    internal static void EnsureSpace(string root, long total = 0, long received = 0)
    {
        var path = Path.GetFullPath(root);
        var drive = DriveInfo.GetDrives().Where(d => path == d.Name ||
            path.StartsWith(Path.EndsInDirectorySeparator(d.Name) ? d.Name : d.Name + Path.DirectorySeparatorChar,
                RuntimePlatform.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            .MaxBy(d => d.Name.Length) ?? new DriveInfo(path);
        long available = drive.AvailableFreeSpace;
        // The raw archive and the personalized copy coexist during packaging.
        if (available < 16 * 1024 * 1024 || total > available - Math.Max(0, total - received))
            throw new IOException("Недостаточно места для IPA на компьютере. Свободно " + StorageAnalysis.Bytes(available));
    }

    internal static IpaDetails Validate(string path, DownloadItem request, CancellationToken ct)
    {
        if (!File.Exists(path)) throw new IOException("Движок не создал IPA.");
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (zip.Entries.Count > 30000 || zip.Entries.Count(e =>
                e.FullName.StartsWith("Payload/", StringComparison.OrdinalIgnoreCase) &&
                e.FullName.EndsWith(".app/Info.plist", StringComparison.OrdinalIgnoreCase) &&
                e.FullName.Count(c => c == '/') == 2) != 1)
                throw new InvalidDataException();

            var buffer = new byte[131072];
            var crc = new Crc32();
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                using var input = entry.Open();
                crc.Reset();
                long length = 0;
                int read;
                while ((read = input.Read(buffer)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    length += read;
                    crc.Append(buffer.AsSpan(0, read));
                }
                if (length != entry.Length || crc.GetCurrentHashAsUInt32() != entry.Crc32)
                    throw new InvalidDataException();
            }
            var details = IpaMetadata.ReadDetails(path);
            if (string.IsNullOrWhiteSpace(details.BundleID) ||
                (details.AppStoreID != null && details.AppStoreID != request.ID) ||
                (request.VersionID != null && details.ExternalVersionID != null && details.ExternalVersionID != request.VersionID))
                throw new InvalidDataException();
            return details;
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException("Проверка IPA не пройдена. Повреждён архив или не совпадают метаданные.", error);
        }
    }

    internal static void Cleanup(string root)
    {
        try
        {
            foreach (var dir in new DirectoryInfo(root).EnumerateDirectories(Prefix + "*"))
            {
                if (!Guid.TryParseExact(dir.Name[Prefix.Length..], "N", out _) ||
                    dir.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1) ||
                    dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                try
                {
                    var marker = new FileInfo(Path.Combine(dir.FullName, Marker));
                    if (!marker.Exists || marker.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    using (marker.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    dir.Delete(true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lease.Dispose();
        try { Directory.Delete(Folder, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
