using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace IpaDesktop
{
    // Presentation state for reports, journal and queue progress; operation lifecycle stays in Desktop.
    public sealed partial class DesktopViewModel
    {
        readonly BufferedJournal journalBuffer = new BufferedJournal();
        readonly object privateGate = new object();
        readonly HashSet<string> reportPrivateValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Запоминает значения для удаления из диагностического отчёта с ограничением размера набора.</summary>
        internal void RegisterPrivate(string value)
        {
            if (String.IsNullOrWhiteSpace(value) || value.Length > 1024) return;
            lock (privateGate) if (reportPrivateValues.Count < 2000) reportPrivateValues.Add(value);
        }
        readonly QueueProgress queueProgress = new QueueProgress();
        readonly CompletionSound completionSound = new CompletionSound();
        OperationReport activeReport;
        OperationReport lastReport;
        Func<Task> noticeRetry;
        QueueBatchViewModel noticeResumeBatch;
        QueueBatchViewModel reportBatch;
        public string NoticeRetryLabel => noticeResumeBatch == null ? "Повторить ошибки" : "Продолжить оставшиеся";
        bool CanContinueNotice(QueueBatchViewModel batch) => batch.Items.Any(x => x.State != QueueItemState.Succeeded) && Queue.CanResumeBatch(batch);
        Task ContinueNotice(QueueBatchViewModel batch) => ResumeStoredBatch(batch,
            batch.Items.Where(x => x.State != QueueItemState.Succeeded).Select(x => x.Seed.Key).ToArray());
        internal void AttachInstallationReport(QueueBatchViewModel batch) => reportBatch = batch;
        internal void ClearClientReport()
        {
            lastReport = null; noticeRetry = null; noticeResumeBatch = null; reportBatch = null;
            OperationNoticeVisible = false;
        }
        /// <summary>Фиксирует самостоятельный снимок очереди и её действие повтора.</summary>
        internal void StartReport(string kind, int total, Func<Task> retry)
        {
            activeReport = new OperationReport { Kind = kind, Total = total };
            noticeRetry = retry; noticeResumeBatch = null; reportBatch = null;
            OperationNoticeVisible = false;
        }
        internal void ReportItem(string name, Exception error)
        {
            Queue.Result(error);
            if (activeReport != null) activeReport.Add(name, error);
        }
        internal void ShowRecoveredInstallation(QueueBatchViewModel batch)
        {
            StartReport("Установка", batch.Items.Count, null);
            AttachInstallationReport(batch);
            foreach (var item in batch.Items.Where(item => item.State == QueueItemState.Succeeded))
                activeReport.Add(item.Name, null);
            lastReport = activeReport;
            RenderNotice();
        }
        void RenderNotice()
        {
            if (lastReport == null) return;
            var names = String.Join(", ", lastReport.Items.Where(x => !x.Success).Take(1).Select(x => x.Name + ": " + x.ShortError));
            bool installation = reportBatch != null && lastReport == activeReport;
            if (installation)
            {
                var done = reportBatch.Items.Count(x => x.State == QueueItemState.Succeeded);
                var remaining = reportBatch.Items.Count - done;
                NoticeText = done + " из " + reportBatch.Items.Count + " установлены" +
                    (reportBatch.CacheCount > 0 ? " · из кэша: " + reportBatch.CacheCount : "") +
                    (remaining > 0 ? " · осталось: " + remaining : "");
                noticeResumeBatch = remaining > 0 ? reportBatch : null;
            }
            else NoticeText = lastReport.Summary + (names.Length == 0 ? "" : " · " + names);
            Changed(nameof(NoticeRetryLabel));
            NoticeTextTip = lastReport.Details;
            var failure = lastReport.Items.LastOrDefault(x => !x.Success);
            NoticeCause = failure?.Cause;
            NoticeCauseVisible = failure != null;
            NoticeRemedy = !String.IsNullOrEmpty(lastReport.StopReason) ? lastReport.StopReason :
                failure == null ? "" : "Что сделать: " + failure.Remedy;
            NoticeRemedyVisible = failure != null || !String.IsNullOrEmpty(lastReport.StopReason);
            bool errors = lastReport.Failed > 0 || !String.IsNullOrEmpty(lastReport.StopReason);
            OperationNoticeBackground = errors ? "#38232C" : lastReport.Canceled ? "#383122" : "#173529";
            OperationNoticeBorder = errors ? "#E17B8B" : lastReport.Canceled ? "#D7BC79" : "#6AB893";
            NoticeRetryVisible = noticeResumeBatch != null || (errors && noticeRetry != null);
            OperationNoticeVisible = true;
            ApplyActions();
        }

        /// <summary>Показывает название приложения и позицию в текущем пакете.</summary>
        internal void BeginQueue(string kind, int index, int total, string app)
        {
            queueProgress.Begin(kind, index, total, app);
            Queue.Begin(index);
            if (kind == "Скачивание") Log("App Store · запрашиваем разрешение и данные загрузки (" + index + "/" + total + ").");
            Status = kind + " " + index + "/" + total + ": " + app;
            RenderQueue();
        }
        /// <summary>Фиксирует итоговые счётчики, прекращая обновление завершённого прогресса.</summary>
        internal void CompleteQueue(int success, int failed)
        {
            queueProgress.Complete(success, failed);
            RenderQueue();
            completionSound.Notify(settings.Settings.SoundsEnabled, success, failed);
            if (activeReport != null) { lastReport = activeReport; RenderNotice(); }
        }
        QueueItemViewModel lastMeasuredItem;
        double? lastMeasuredPercent;
        string lastMeasuredTransfer;
        bool OperationProgressChanged(QueueProgressSnapshot progress) =>
            lastMeasuredPercent != progress.ItemPercent || lastMeasuredTransfer != progress.TransferText;

        /// <summary>Отрисовывает снимок прогресса в UI-потоке без прямого доступа фоновых процессов к Avalonia.</summary>
        void RenderQueue()
        {
            var progress = queueProgress.Snapshot();
            OperationDetail = progress.StatusText;
            TransferDetail = progress.TransferText;
            ProgressTip = progress.Text;
            if (!progress.Active) return;
            if (Queue.CurrentItem?.State == QueueItemState.Running &&
                (OperationProgressChanged(progress) || lastMeasuredItem != Queue.CurrentItem))
            {
                lastMeasuredItem = Queue.CurrentItem;
                lastMeasuredPercent = progress.ItemPercent;
                lastMeasuredTransfer = progress.TransferText;
                Queue.Measure(progress.ItemPercent, progress.TransferText);
                queueDirty = true;
            }
            Indeterminate = IsBusy && progress.Indeterminate;
            Progress = progress.Value;
        }
        /// <summary>Передаёт метрики прогрессу, а обычные сообщения — в ограниченный буфер журнала.</summary>
        internal void Log(string text)
        {
            string phase = text switch
            {
                "IPA_RAW_CACHE_HIT" => OperationQueueViewModel.CachePhase,
                "IPA_RAW_CACHE_MISS" => OperationQueueViewModel.DownloadPhase,
                _ => null
            };
            if (phase != null)
            {
                var item = Queue.CurrentItem;
                if (item?.Kind == "Скачивание") item.RecordTransfer(phase);
                Interaction.Post(() => Queue.SetPhase(item, phase));
                journalBuffer.Add(phase);
                return;
            }
            if (downloads is ApplicationDownloads active && text?.StartsWith("PROGRESS:", StringComparison.Ordinal) == true &&
                TransferUpdate.Parse(text, false)?.ByteCounts is { } bytes)
                active.CheckSize(bytes.Received, bytes.Total);
            if (queueProgress.Feed(text)) return;
            journalBuffer.Add(text);
        }
        /// <summary>Переносит накопленные сообщения журнала в интерфейс.</summary>
        void FlushJournal(bool all = false)
        {
            string chunk;
            do { chunk = journalBuffer.Drain(); AppendJournal(chunk); } while (all && chunk.Length > 0);
        }
        void ShowJournal() { FlushJournal(true); Interaction.ShowJournal(this); }
        Task PreviewDiagnostics() => Interaction.ShowText("Диагностика без личных данных", BuildDiagnosticReport());
        string BuildDiagnosticReport()
        {
            FlushJournal(true);
            List<string> privateValues;
            lock (privateGate) privateValues = reportPrivateValues.ToList();
            privateValues.Add(Environment.UserName);
            var email = Account.AccountLabel;
            if (email?.Contains("@") == true) privateValues.Add(email);
            foreach (var device in Files.DeviceList.Items.Cast<DeviceRow>()) { privateValues.Add(device.ID); privateValues.Add(device.Name); }
            return DiagnosticReport.Create(JournalText, settings.Settings.Version ?? "not installed", (settings.Settings.DeviceVersion ?? "not installed") + Environment.NewLine + Updates.DeviceComponents, privateValues);
        }
        async Task ExportDiagnostics()
        {
            var report = BuildDiagnosticReport();
            if (!await Interaction.ExportText("IPA-Desktop-diagnostic-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt", report)) return;
            Log("Отчёт диагностики сохранён.");
        }
        /// <summary>Показывает ошибку пользователю и сохраняет сообщение в журнале.</summary>
        internal void Error(Exception e)
        {
            Log(e.Message);
            var failure = ErrorLocalizer.Describe(e);
            Status = failure.Title;
            if (activeReport != null && (e is DeviceConnectionException or AppleAccountException || reportBatch != null)) activeReport.StopReason = failure.Description + "\nЧто сделать: " + failure.Remedy;
            if (activeReport == null || (reportBatch == null && activeReport.Failed == 0 && activeReport.Succeeded == 0))
            {
                lastReport = new OperationReport { Kind = "Операция", Total = 1 };
                lastReport.Add(activeReport == null ? "Ошибка операции" : activeReport.Kind, e);
                noticeRetry = null;
            }
            else lastReport = activeReport;
            RenderNotice();
        }
    }
}
