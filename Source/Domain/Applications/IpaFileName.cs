using System;
using System.Text;

namespace IpaDesktop;

/// <summary>Формирует переносимые имена IPA независимо от файловой системы и запуска движка.</summary>
internal static class IpaFileName
{
    // Оставляем место для префикса Windows, номера копии и расширения в пределах 255 байт UTF-8.
    const int MaxStemBytes = 243; // 255 минус «_» и « (1000).ipa»

    public static string Temporary(DownloadItem item)
    {
        var title = Component(item.Name, 48) ?? "App";
        return ProtectDeviceName($"{title}-{item.ID}-{Guid.NewGuid():N}") + ".ipa";
    }

    public static string Stem(DownloadItem item, IpaDetails details, State settings)
    {
        var suffix = "";
        if (settings.IpaNameVersion && Component(details.Version, 20) is string version)
            suffix += " — " + version;
        if (settings.IpaNameMinimumOS && Component(details.MinimumOS, 12) is string minimum)
            suffix += " — iOS " + minimum + "+";
        if (settings.IpaNameAppId)
            suffix += " — " + item.ID;

        int available = MaxStemBytes - Encoding.UTF8.GetByteCount(suffix);
        var title = Component(details.AppName, 64, available) ?? Component(item.Name, 64, available) ?? "App";
        return ProtectDeviceName(title + suffix);
    }

    static string Component(string text, int limit, int byteLimit = MaxStemBytes)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        const string forbidden = "<>:\"/\\|?*";
        var result = new StringBuilder(limit);
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || (rune.IsAscii && forbidden.Contains((char)rune.Value))) continue;
            if (result.Length + rune.Utf16SequenceLength > limit || rune.Utf8SequenceLength > byteLimit) break;
            result.Append(rune.ToString());
            byteLimit -= rune.Utf8SequenceLength;
        }
        var cleaned = result.ToString().Trim().Trim('.').Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    static string ProtectDeviceName(string stem)
    {
        var first = stem.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        bool port = first.Length == 4 && (first[..3] is "COM" or "LPT") &&
                    (char.IsDigit(first[3]) || first[3] is '¹' or '²' or '³');
        return port || first is "CON" or "PRN" or "AUX" or "NUL" ? "_" + stem : stem;
    }
}
