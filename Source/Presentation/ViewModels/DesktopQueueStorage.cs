using System;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IpaDesktop;

public sealed partial class DesktopViewModel
{
    QueueArchiveStore queueStore;
    bool queueStoreBlocked;
    DateTime lastQueueSave;
    bool queueDirty;
    Task queueWrite = Task.CompletedTask;
    QueueArchive pendingArchive;
    internal static string AccountHint(string email)
    {
        int at = email.IndexOf('@');
        return at > 0 ? email.Substring(0, Math.Min(2, at)) + "…" + email.Substring(at) : "…" + email.Substring(Math.Max(0, email.Length - 4));
    }
    internal string CurrentAccountEmail { get; private set; }
    internal void SetAccountIdentity(string email)
    {
        CurrentAccountEmail = String.IsNullOrWhiteSpace(email) ? null : email.Trim();
        AccountKey = String.IsNullOrWhiteSpace(email) ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant())));
        Queue.Refresh();
    }
    internal async Task<string> RequireAccountAsync(CancellationToken ct, string expected = null)
    {
        Log("App Store · проверяем сохранённую сессию ipatool.");
        var email = await accounts.GetEmailAsync(ct);
        Log("App Store · сохранённая сессия прочитана. Доступ к загрузке ещё не проверен.");
        SetAccountIdentity(email); RegisterPrivate(email);
        if (expected != null && expected != AccountKey) throw new InvalidOperationException("Очередь создана для другого Apple Account. Войдите в исходный аккаунт или создайте новую очередь.");
        return email;
    }
    void ConfigureQueueStorage()
    {
        queueStore = new QueueArchiveStore(paths.Root);
        try { Queue.Restore(queueStore.Load(), (batch, keys) => _ = RunAsyncCommand(() => ResumeStoredBatch(batch, keys))); }
        catch (Exception error)
        {
            queueStoreBlocked = true; Queue.StorageStatus = "История не прочитана; файл сохранён. «Сбросить историю» создаст его резервную копию."; Log("История очереди не загружена: " + error.Message);
        }
        Queue.PersistRequested = SaveQueue;
        ResetQueueHistoryCommand = AsyncCommand(async () =>
        {
            if (IsBusy || !await Interaction.Confirm("Сброс истории", "Сохранить резервную копию истории и очистить список операций? IPA останутся на диске.")) return;
            if (IsBusy || IsClosing) return;
            await queueWrite;
            if (IsBusy || IsClosing) return;
            queueStore.Backup();
            queueStoreBlocked = false;
            Queue.ClearHistory();
        });
    }
    void SaveQueue()
    {
        if (queueStore == null || queueStoreBlocked) return;
        queueDirty = false;
        lastQueueSave = DateTime.UtcNow;
        try
        {
            pendingArchive = QueueArchiveStore.Capture(Queue);
            if (queueWrite.IsCompleted) queueWrite = PersistAsync();
        }
        catch (IOException error) { Queue.StorageStatus = error.Message; }
    }

    async Task PersistAsync()
    {
        while (pendingArchive is { } snapshot)
        {
            pendingArchive = null;
            try
            {
                await Task.Run(() => queueStore.Save(snapshot));
                Queue.StorageStatus = "История сохранена. После перезапуска подтвердите аккаунт или связь с исходным iPhone.";
            }
            catch (Exception)
            {
                queueDirty = true;
                Queue.StorageStatus = "Не удалось сохранить историю. Проверьте место и доступ к папке программы.";
            }
        }
    }

    internal void ResetClientWorkspace()
    {
        Queue.ArchiveSession();
        search.ResetClientSelection();
        files.ResetClientSelection();
        appSets.ResetClientSelection();
        ClearClientReport();
        ConnectionNoticeVisible = false;
        SelectedTab = 0;
        Status = "Готово к следующему клиенту";
        ApplyActions();
    }
    internal bool CanUseBatchAccount(QueueBatchViewModel batch) =>
        !batch.Archived && (batch.AccountKey == null || (!protection.RequiresLogin && batch.AccountKey == AccountKey));
    internal async Task ResumeStoredBatch(QueueBatchViewModel batch, IReadOnlyCollection<string> keys)
    {
        if (IsBusy || IsClosing || !Queue.CanResumeBatch(batch)) return;
        var seeds = batch.Items.Where(x => keys.Contains(x.Seed.Key) && x.State != QueueItemState.Succeeded).Select(x => x.Seed).ToList();
        if (batch.Kind == "Скачивание")
        {
            if (batch.AccountKey == null) throw new InvalidOperationException("У старой очереди нет подтверждённого аккаунта. Добавьте приложения в новую очередь.");
            search.StartDownloads(seeds.Select(seed =>
            {
                var parts = seed.Key.Split('@');
                if (parts.Length != 2 || !AppSetRules.ValidId(parts[0]) || (parts[1] != "latest" && !AppSetRules.ValidId(parts[1]))) throw new InvalidDataException("Некорректная сохранённая загрузка.");
                return new DownloadItem { ID = parts[0], VersionID = parts[1] == "latest" ? null : parts[1], Name = seed.Name };
            }).ToList(), false, batch);
        }
        else
        {
            var comparer = RuntimePlatform.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var available = (await localApps.ListAsync(LifetimeToken)).ToDictionary(row => row.Path, comparer);
            var rows = new List<LocalRow>();
            foreach (var seed in seeds)
            {
                if (!available.TryGetValue(seed.Key, out var row)) throw new IOException("IPA больше нет в папке приложения: " + seed.Name + ". Добавьте файл заново.");
                var file = new FileInfo(row.Path);
                if (seed.FileSize > 0 && (file.Length != seed.FileSize || file.LastWriteTimeUtc.Ticks != seed.ModifiedTicks)) throw new IOException("IPA изменился после сохранения очереди: " + seed.Name + ". Добавьте его заново.");
                rows.Add(row);
            }
            if (Queue.CanResumeBatch(batch)) await files.StartInstall(rows, batch);
        }
    }
    internal Task StartSetInstallation(List<LocalRow> rows, string target, string accountKey, string account,
        IReadOnlyDictionary<string, string> sources, int cacheCount) =>
        files.StartInstall(rows, expectedDevice: target, expectedAccount: accountKey, accountEmail: account, sources: sources, cacheCount: cacheCount);
    internal bool CanVerifyPhone(string key) => files.CanResume(key);
    internal void ReportDeviceFailure(DeviceRow phone, DeviceConnectionException error) => files.MarkConnectionLost(phone, error);
    internal void ResolveVerifiedFile(string path) => files.ResolveVerified(path);
    internal void AddLibraryApps(IEnumerable<LibraryApp> rows)
    {
        var selected = rows.ToList(); if (selected.Count == 0 || selected.Any(x => !x.Downloadable)) throw new InvalidOperationException("У части выбранных записей нет подтверждённого App Store ID приложения iOS. Выберите приложения с ID.");
        AddSetApps(selected.Select(x => new AppRow { ID = x.ID, Name = x.Name }));
    }
}
