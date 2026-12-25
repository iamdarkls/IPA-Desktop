using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
namespace IpaDesktop
{
    /// <summary>Разбирает сообщения движка, установщика и наблюдателя временного файла.</summary>
    public sealed class TransferUpdate
    {
        public bool IsMeasurement { get; set; }
        public double Percent { get; set; }
        public (long Received, long Total)? ByteCounts { get; set; }
        public string Metrics { get; set; }
        internal static string FormatSpeed(double? bytesPerSecond) =>
            bytesPerSecond is double rate
                ? "≈ " + (rate / 1048576.0).ToString("0.0", CultureInfo.CurrentCulture) + " МБ/с"
                : "измерение скорости…";

        public static TransferUpdate Parse(string line, bool installing)
        {
            if (line == null) return null;
            var sample = Regex.Match(line, @"^FILE_TRANSFER:(\d+):(\?|\d+(?:\.\d+)?)$");
            if (sample.Success)
            {
                long bytes; double rate;
                if (!Int64.TryParse(sample.Groups[1].Value, out bytes)) return null;
                double? speed = null;
                if (sample.Groups[2].Value != "?")
                {
                    if (!Double.TryParse(sample.Groups[2].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out rate) || Double.IsInfinity(rate)) return null;
                    speed = rate;
                }
                return new TransferUpdate { IsMeasurement = true, Metrics = "записано " + StorageAnalysis.Bytes(bytes) + " · " + FormatSpeed(speed) };
            }
            var bytesProgress = Regex.Match(line, @"^PROGRESS:(\d+):(\d+)$");
            if (bytesProgress.Success &&
                Int64.TryParse(bytesProgress.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var received) &&
                Int64.TryParse(bytesProgress.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var total))
                return new TransferUpdate { ByteCounts = (received, total) };

            var match = Regex.Match(line, @"^PROGRESS:(\d{1,3})\s*$");
            if (!match.Success && installing) match = Regex.Match(line, @"\((\d{1,3})%\)\s*$");
            if (match.Success)
            {
                int percent;
                if (!Int32.TryParse(match.Groups[1].Value, out percent) || percent > 100) return null;
                return new TransferUpdate { Percent = percent };
            }
            match = Regex.Match(line, @"^Downloading:\s*(\d{1,3})%.*\((\d+(?:\.\d+)?\s*(?:MB|GB)/\d+(?:\.\d+)?\s*(?:MB|GB),\s*\d+(?:\.\d+)?\s*MB/s)\)");
            if (!match.Success) return null;
            var value = Double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            return value <= 100 ? new TransferUpdate { Percent = value, Metrics = match.Groups[2].Value } : null;
        }
    }
    /// <summary>Согласованные значения для одного обновления интерфейса.</summary>
    public readonly record struct QueueProgressSnapshot(
        bool Active, double Value, double? ItemPercent, string StatusText, string TransferText)
    {
        public bool Indeterminate => !ItemPercent.HasValue;
        public string Text => string.IsNullOrEmpty(TransferText) ? StatusText : StatusText + " · " + TransferText;
    }

    /// <summary>Объединяет данные движка и локальные измерения для текущей операции.</summary>
    public sealed class QueueProgress
    {
        readonly System.Threading.Lock gate = new();
        readonly Stopwatch elapsed = new();
        readonly FileTransferMeter downloadMeter = new();
        string kind, name, metrics, fileMetrics, summary;
        int index, count;
        double? percent;
        public void Reset()
        {
            lock (gate)
            {
                kind = summary = metrics = fileMetrics = null;
                percent = null;
                index = count = 0;
                elapsed.Reset();
            }
        }

        public void Begin(string operation, int position, int total, string app)
        {
            lock (gate)
            {
                kind = operation;
                index = position;
                count = total;
                name = app;
                metrics = fileMetrics = summary = null;
                percent = null;
                downloadMeter.Reset();
                elapsed.Restart();
            }
        }

        /// <summary>Разбирает реальный вывод CLI под блокировкой; неподдерживаемые метрики не выдумываются.</summary>
        public bool Feed(string line)
        {
            lock (gate)
            {
                if (kind == null || summary != null) return false;
                var update = TransferUpdate.Parse(line, kind == "Установка");
                if (update == null) return false;
                if (update.ByteCounts is { } bytes)
                {
                    if (kind != "Скачивание") return false;
                    percent = bytes.Total > 0 ? Math.Min(100.0, 100.0 * bytes.Received / bytes.Total) : null;
                    var sample = downloadMeter.Sample(bytes.Received, elapsed.Elapsed.TotalSeconds);
                    string volume = StorageAnalysis.Bytes(bytes.Received);
                    if (bytes.Total > 0) volume += " / " + StorageAnalysis.Bytes(bytes.Total);
                    metrics = volume + " · " + TransferUpdate.FormatSpeed(sample.BytesPerSecond);
                    if (bytes.Total > bytes.Received && sample.BytesPerSecond is > 0)
                    {
                        double seconds = Math.Ceiling((bytes.Total - bytes.Received) / sample.BytesPerSecond.Value);
                        if (seconds < 86400)
                            metrics += " · осталось ≈ " + TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss");
                    }
                    return true;
                }
                if (update.IsMeasurement)
                {
                    if (kind != "Скачивание") return false;
                    fileMetrics = update.Metrics;
                    return true;
                }

                percent = update.Percent;
                // Older progress lines can interleave with byte counters for the same transfer.
                if (update.Metrics != null) metrics = update.Metrics;
                return true;
            }
        }
        public void Complete(int success, int failures)
        {
            lock (gate)
            {
                summary = $"Готово: {success} · ошибок: {failures} · всего: {count}";
                percent = 100;
                index = count;
                elapsed.Stop();
            }
        }
        /// <summary>Фиксирует отмену или ошибку и прекращает приём поздних сообщений прогресса.</summary>
        public void Stop(string reason)
        {
            lock (gate)
            {
                if (kind == null || summary != null) return;
                elapsed.Stop();
                summary = $"{reason} · {index}/{count}: {name}";
            }
        }
        public QueueProgressSnapshot Snapshot()
        {
            lock (gate)
            {
                double value = count > 0 ? 100.0 * (index - 1 + (percent ?? 0) / 100.0) / count : 0;
                return new(kind != null, value, percent, Describe(), MetricsText());
            }
        }

        string MetricsText()
        {
            return kind == "Скачивание" && summary == null ? metrics ?? fileMetrics ?? "объём и скорость недоступны" : "";
        }
        string Describe()
        {
            if (kind == null) return "";
            if (summary != null) return summary;
            string text = kind + " " + index + "/" + count + ": " + name + " · осталось после текущего: " + Math.Max(0, count - index) + " · " +
                (percent.HasValue ? percent.Value.ToString("0") + "%" : "выполняется") + " · " + elapsed.Elapsed.ToString(@"hh\:mm\:ss");
            if (kind == "Скачивание" && percent.HasValue && percent.Value >= 100) text += " · проверка и подготовка IPA";
            return text;
        }

        public double? ItemPercent => Snapshot().ItemPercent;
        public bool Active => Snapshot().Active;
        public double Value => Snapshot().Value;
        public bool Indeterminate => Snapshot().Indeterminate;
        public string TransferText => Snapshot().TransferText;
        public string StatusText => Snapshot().StatusText;
        public string Text => Snapshot().Text;
    }
}
