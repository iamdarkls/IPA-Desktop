using System;
using System.IO;
using System.Threading.Tasks;

namespace IpaDesktop;

public sealed partial class DesktopViewModel
{
    public OperationCommand ExportBackupCommand { get; private set; }
    public OperationCommand ImportBackupCommand { get; private set; }

    void ConfigureBackup(IAppSets sets)
    {
        ExportBackupCommand = AsyncCommand(async () =>
        {
            var path = await Interaction.PickBackup(true);
            if (path == null || IsBusy || IsClosing) return;
            var relative = Path.GetRelativePath(paths.Root, path);
            bool outside = Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            if (!outside || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Сохраните файл .json вне папки данных IPA Desktop.");
            await RunWorkAsync("Экспорт настроек и наборов…", ct => Task.Run(() =>
            {
                var backup = WorkspaceBackup.Create(settings.Settings, sets);
                var json = JsonCodec.Serialize(backup);
                if (System.Text.Encoding.UTF8.GetByteCount(json) > 1999997)
                    throw new IOException("Размер копии превышает 2 МБ.");
                ct.ThrowIfCancellationRequested();
                AtomicFile.WriteUtf8(path, json);
            }, ct));
        });
        ImportBackupCommand = AsyncCommand(async () =>
        {
            var path = await Interaction.PickBackup(false);
            if (path == null || IsBusy || IsClosing || sets is not AppSetStore store) return;
            await RunWorkAsync("Импорт настроек и наборов…", async ct =>
            {
                if (new FileInfo(path).Length > 2000000) throw new IOException("Размер копии превышает 2 МБ.");
                var backup = WorkspaceBackup.Parse(await File.ReadAllTextAsync(path, ct));
                if (!await Interaction.Confirm("Импорт настроек и наборов",
                    $"Применить настройки и импортировать наборы ({backup.Sets.Count})? Наборы с совпадающими именами будут заменены.")) return;
                ct.ThrowIfCancellationRequested();
                backup.Restore(settings, store);
                ArchiveCache.Limit = settings.Settings.IpaCacheGiB;
                appSets.RefreshSets();
            });
        });
        ExportBackupCommand.SetAvailability(() => !IsBusy && !IsClosing);
        ImportBackupCommand.SetAvailability(() => !IsBusy && !IsClosing && sets is AppSetStore);
    }
}
