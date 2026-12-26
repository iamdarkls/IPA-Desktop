using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace IpaDesktop;

public enum QueueItemState { Waiting, Running, Succeeded, Failed, Paused, Interrupted, Uncertain }
public sealed record QueueSeed(string Key, string Name, string Version)
{
    public string BundleID { get; init; }
    public string Build { get; init; }
    public long FileSize { get; init; }
    public long ModifiedTicks { get; init; }
}

public sealed class QueueItemViewModel : ObservableObject
{
    public QueueSeed Seed { get; }
    public QueueBatchViewModel Batch { get; }
    QueueItemState state;
    double? percent;
    string detail = "Ожидает запуска";
    internal string Phase { get; private set; }
    string transferPhase;
    internal string TransferPhase => System.Threading.Volatile.Read(ref transferPhase);
    internal void RecordTransfer(string phase) => System.Threading.Volatile.Write(ref transferPhase, phase);
    public QueueItemViewModel(QueueSeed seed, QueueBatchViewModel batch) { Seed = seed; Batch = batch; }
    public string Name => Seed.Name;
    public string Version => String.IsNullOrWhiteSpace(Seed.Version) ? "Не указана" : Seed.Version;
    public string Kind => Batch.Kind;
    public string Target => Batch.TargetLabel;
    public QueueItemState State => state;
    public double Progress => state == QueueItemState.Succeeded ? 100 : percent ?? 0;
    public bool Indeterminate => state == QueueItemState.Running && !percent.HasValue;
    public string ProgressText => state == QueueItemState.Succeeded ? "100%" : percent.HasValue ? percent.Value.ToString("0") + "%" : "—";
    public string Detail => Phase == null ? detail : String.IsNullOrWhiteSpace(detail) ? Phase : Phase + " · " + detail;
    public string Status => Batch.Archived ? "В истории · " + StateLabel : StateLabel;
    string StateLabel => state switch
    {
        QueueItemState.Running => Phase ?? "Выполняется",
        QueueItemState.Succeeded => "Готово",
        QueueItemState.Failed => "Ошибка",
        QueueItemState.Paused => "Не запущено",
        QueueItemState.Interrupted => "Прервано",
        QueueItemState.Uncertain => "Проверьте на iPhone",
        _ => "Ожидает"
    };
    public void Update(QueueItemState value, string message, double? progress = null)
    {
        if (value == QueueItemState.Waiting) { Phase = null; RecordTransfer(null); }
        state = value; detail = message; percent = value == QueueItemState.Waiting ? null : value == QueueItemState.Succeeded ? 100 : progress ?? percent;
        foreach (var property in new[] { nameof(State), nameof(Status), nameof(Detail), nameof(Progress), nameof(ProgressText), nameof(Indeterminate) }) Changed(property);
    }
    internal void NotifyArchived() => Changed(nameof(Status));
    internal void SetPhase(string value) { Phase = value; detail = ""; Changed(nameof(Status)); Changed(nameof(Detail)); }
    public bool Measure(double? value, string metrics)
    {
        if (state != QueueItemState.Running) return false;
        var next = string.IsNullOrWhiteSpace(metrics) ? detail : metrics;
        if (percent == value && detail == next) return false;
        if (percent != value)
        {
            percent = value;
            Changed(nameof(Progress));
            Changed(nameof(ProgressText));
            Changed(nameof(Indeterminate));
        }
        if (detail != next)
        {
            detail = next;
            Changed(nameof(Detail));
        }
        return true;
    }
}

public sealed class QueueBatchViewModel
{
    public string Kind { get; init; }
    public string TargetKey { get; init; }
    public string TargetLabel { get; init; }
    public string AccountKey { get; init; }
    public int CacheCount { get; init; }
    public bool Archived { get; internal set; }
    public List<QueueItemViewModel> Items { get; } = new();
    public Action<IReadOnlyCollection<string>> Resume { get; init; }
}

/// <summary>In-memory queue history. Successful items are never included in a resume request.</summary>
public sealed class OperationQueueViewModel : ObservableObject
{
    internal const string CachePhase = "Собираем из кэша";
    internal const string DownloadPhase = "Скачиваем с App Store";
    public ObservableCollection<QueueItemViewModel> Items { get; } = new();
    bool showHistory;
    public bool ShowHistory
    {
        get => showHistory;
        set
        {
            if (!Set(ref showHistory, value)) return;
            if (!value && Selected?.Batch.Archived == true) Selected = null;
            RefreshVisibleItems();
        }
    }
    QueueItemViewModel[] visibleItems = Array.Empty<QueueItemViewModel>();
    public IEnumerable<QueueItemViewModel> VisibleItems => visibleItems;
    void RefreshVisibleItems()
    {
        var rows = Items.Where(x => ShowHistory || !x.Batch.Archived).ToArray();
        if (visibleItems.SequenceEqual(rows)) return;
        visibleItems = rows; Changed(nameof(VisibleItems)); Changed(nameof(IsEmpty));
    }
    IReadOnlyList<QueueItemViewModel> active = Array.Empty<QueueItemViewModel>();
    QueueItemViewModel current, selected;
    bool busy;
    internal QueueItemViewModel CurrentItem => System.Threading.Volatile.Read(ref current);
    public Action PersistRequested { get; set; }
    string storageStatus = "История сохраняется на этом компьютере; продолжение запускается вручную.";
    public string StorageStatus { get => storageStatus; set => Set(ref storageStatus, value); }
    public Action<QueueItemViewModel> VerifyRequested { get; set; }
    public Func<QueueItemViewModel, bool> CanVerify { get; set; } = _ => false;
    public DelegateCommand VerifyCommand { get; }
    public void ClearHistory() { if (busy) return; Items.Clear(); Selected = null; active = Array.Empty<QueueItemViewModel>(); current = null; Refresh(); PersistRequested?.Invoke(); }
    public void AcceptInstalled(QueueItemViewModel item, bool automatic = false)
    {
        if (item.Kind != "Установка") throw new InvalidOperationException();
        foreach (var row in Items.Where(x => !x.Batch.Archived && (!automatic || x.Batch == item.Batch) && x.Kind == item.Kind && x.Batch.AccountKey == item.Batch.AccountKey && x.Batch.TargetKey == item.Batch.TargetKey && x.Seed.Key == item.Seed.Key))
            row.Update(QueueItemState.Succeeded, automatic
                ? "Версия и сборка подтверждены на исходном iPhone."
                : "Нужная версия найдена на iPhone; пользователь подтвердил завершение.", 100);
        Refresh(); PersistRequested?.Invoke();
    }
    public void Restore(QueueArchive archive, Action<QueueBatchViewModel, IReadOnlyCollection<string>> resume)
    {
        foreach (var record in archive.Batches)
        {
            QueueBatchViewModel batch = null;
            batch = new() { Kind = record.Kind, TargetKey = record.TargetKey, TargetLabel = record.TargetLabel, AccountKey = record.AccountKey, CacheCount = record.CacheCount, Archived = record.Archived, Resume = keys => resume(batch, keys) };
            foreach (var value in record.Items)
            {
                var row = new QueueItemViewModel(value.Seed, batch);
                var state = value.State == QueueItemState.Running ? (record.Kind == "Установка" ? QueueItemState.Uncertain : QueueItemState.Interrupted) : value.State == QueueItemState.Waiting ? QueueItemState.Paused : value.State;
                row.Update(state, value.State is QueueItemState.Running or QueueItemState.Waiting ? "Программа была закрыта. Перепроверьте результат и продолжите вручную." : value.Detail, value.Percent);
                batch.Items.Add(row); Items.Add(row);
            }
        }
        RefreshVisibleItems();
        Selected = Items.FirstOrDefault(x => !x.Batch.Archived && x.State != QueueItemState.Succeeded) ?? Items.FirstOrDefault(x => !x.Batch.Archived); Refresh();
    }
    public Func<QueueBatchViewModel, bool> CanResumeBatch { get; set; } = _ => false;
    public QueueItemViewModel Selected
    {
        get => selected;
        set { if (Set(ref selected, value)) { Changed(nameof(SelectionDetail)); Refresh(); } }
    }
    public int PendingCount => Items.Count(x => !x.Batch.Archived && x.State != QueueItemState.Succeeded);
    public string TabTitle => PendingCount == 0 ? "Очередь" : "Очередь (" + PendingCount + ")";
    public string Summary => "Всего: " + Items.Count + " · готово: " + Items.Count(x => x.State == QueueItemState.Succeeded) +
        " · осталось в работе: " + PendingCount;
    public string EmptyMessage => "Здесь появятся скачивания и установки. История сохраняется между запусками.";
    public bool IsEmpty => !VisibleItems.Any();
    public string SelectionDetail => selected?.Detail ?? "Выберите строку, чтобы увидеть результат и доступное действие.";
    public string ResumeHint => busy ? "Выполняется операция. Можно отменить её кнопкой внизу; продолжение всегда запускается вручную." : selected == null ? "Выберите операцию в очереди." :
        selected.Batch.Archived ? "Сессия завершена. Операция сохранена в истории." :
        !selected.Batch.Items.Any(x => x.State != QueueItemState.Succeeded) ? "Эта очередь завершена." :
        !CanResumeBatch(selected.Batch) ? (selected.Batch.Kind == "Установка" ? "Восстановите связь с тем же iPhone перед продолжением." : "Проверьте аккаунт и ограничения входа перед продолжением.") :
        "Продолжение — вручную. Готовые элементы повторяться не будут; после обрыва сначала проверьте результат на iPhone.";
    public DelegateCommand ResumeCommand { get; }
    public DelegateCommand ClearCompletedCommand { get; }
    public OperationQueueViewModel()
    {
        VerifyCommand = new(() => VerifyRequested?.Invoke(selected), () => !busy && selected != null && !selected.Batch.Archived && CanVerify(selected));
        ResumeCommand = new(() => selected.Batch.Resume(selected.Batch.Items.Where(x => x.State != QueueItemState.Succeeded).Select(x => x.Seed.Key).ToArray()),
            () => !busy && selected != null && !selected.Batch.Archived && selected.Batch.Items.Any(x => x.State != QueueItemState.Succeeded) && CanResumeBatch(selected.Batch));
        ClearCompletedCommand = new(() =>
        {
            foreach (var item in Items.Where(x => x.State == QueueItemState.Succeeded).ToArray()) Items.Remove(item);
            if (selected != null && !Items.Contains(selected)) Selected = Items.FirstOrDefault();
            Refresh(); PersistRequested?.Invoke();
        }, () => !busy && Items.Any(x => x.State == QueueItemState.Succeeded));
    }
    public QueueBatchViewModel Start(string kind, IEnumerable<QueueSeed> seeds, string targetKey, string targetLabel,
        Action<IReadOnlyCollection<string>> resume, QueueBatchViewModel previous = null, string accountKey = null, int cacheCount = 0)
    {
        var batch = previous ?? new QueueBatchViewModel { Kind = kind, TargetKey = targetKey, TargetLabel = targetLabel, AccountKey = accountKey, CacheCount = cacheCount, Resume = resume };
        var rows = new List<QueueItemViewModel>();
        foreach (var seed in seeds.ToArray())
        {
            var row = previous?.Items.FirstOrDefault(x => x.Seed.Key == seed.Key && x.State != QueueItemState.Succeeded);
            if (row == null) { row = new(seed, batch); batch.Items.Add(row); Items.Add(row); }
            row.Update(QueueItemState.Waiting, "Ожидает запуска"); rows.Add(row);
        }
        active = rows; current = null; RefreshVisibleItems(); Selected = rows.FirstOrDefault(); Refresh(); PersistRequested?.Invoke();
        return batch;
    }
    public void Begin(int position)
    {
        current = active[position - 1]; Selected = current; current.Update(QueueItemState.Running, "");
        current.SetPhase(current.Kind == "Установка" ? "Готовый IPA найден" : "Проверяем доступ в App Store");
        Refresh(); PersistRequested?.Invoke();
    }
    public void Result(Exception error)
    {
        if (current == null) return;
        if (current.TransferPhase != null && current.Phase != current.TransferPhase) current.SetPhase(current.TransferPhase);
        var failure = error == null ? null : ErrorLocalizer.Describe(error);
        current.Update(error == null ? QueueItemState.Succeeded : error is DeviceConnectionException ? QueueItemState.Uncertain : QueueItemState.Failed,
            error == null ? "Операция завершена успешно." : failure.Description +
                (error is DeviceConnectionException ? "\nПеред повтором проверьте, установилось ли приложение на iPhone." : ""));
        if (error == null)
        {
            // A legacy retry action may start another batch. Resolve the same unfinished IPA in older batches too.
            foreach (var row in Items.Where(x => x != current && !x.Batch.Archived && x.State != QueueItemState.Succeeded && x.Seed.Key == current.Seed.Key &&
                         x.Batch.Kind == current.Batch.Kind && x.Batch.TargetKey == current.Batch.TargetKey && x.Batch.AccountKey == current.Batch.AccountKey))
                row.Update(QueueItemState.Succeeded, "Операция завершена при повторе в другой очереди.", 100);
        }
        current = null; Refresh(); PersistRequested?.Invoke();
    }
    public void Stop(string reason, bool canceled)
    {
        if (current != null && current.State == QueueItemState.Running)
            current.Update(canceled ? QueueItemState.Interrupted : QueueItemState.Uncertain, reason + " Проверьте результат перед повтором.");
        foreach (var item in active.Where(x => x.State == QueueItemState.Waiting)) item.Update(QueueItemState.Paused, reason + " Автоматического продолжения не будет.");
        current = null; active = Array.Empty<QueueItemViewModel>(); Refresh(); PersistRequested?.Invoke();
    }
    internal void SetPhase(QueueItemViewModel item, string phase)
    {
        if (item == null || item != current || item.Kind != "Скачивание") return;
        item.SetPhase(phase); Changed(nameof(SelectionDetail));
    }
    public bool Measure(double? percent, string metrics)
    {
        if (current?.Measure(percent, metrics) != true) return false;
        Changed(nameof(SelectionDetail));
        return true;
    }
    internal void ArchiveSession()
    {
        foreach (var batch in Items.Select(x => x.Batch).Distinct()) batch.Archived = true;
        foreach (var item in Items) item.NotifyArchived();
        Selected = null;
        ShowHistory = false;
        active = Array.Empty<QueueItemViewModel>();
        current = null;
        Refresh();
        PersistRequested?.Invoke();
    }
    public void SetBusy(bool value) { busy = value; Refresh(); }
    public void Refresh()
    {
        RefreshVisibleItems();
        Changed(nameof(PendingCount)); Changed(nameof(TabTitle)); Changed(nameof(Summary)); Changed(nameof(IsEmpty)); Changed(nameof(SelectionDetail)); Changed(nameof(ResumeHint));
        ResumeCommand.Refresh(); ClearCompletedCommand.Refresh(); VerifyCommand.Refresh();
    }
}
