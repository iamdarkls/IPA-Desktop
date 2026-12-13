using System;
using System.Collections.Generic;

namespace IpaDesktop;

public static class AppStoreReference
{
    public static bool TryGetId(string text, out string id)
    {
        id = text;
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            uri.Host.Equals("apps.apple.com", StringComparison.OrdinalIgnoreCase))
        {
            var path = uri.AbsolutePath.TrimEnd('/');
            id = path[(path.LastIndexOf('/') + 1)..];
            if (!id.StartsWith("id", StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (id?.StartsWith("id", StringComparison.OrdinalIgnoreCase) == true) id = id[2..];
        return AppSetStore.ValidId(id);
    }

    public static List<AppRow> ParseList(string text)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var apps = new List<AppRow>();
        var tokens = (text ?? "").Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (!TryGetId(token, out var id)) throw new ArgumentException("Введите App Store ID или ссылку apps.apple.com. Разделяйте записи пробелом, запятой или новой строкой.");
            if (!ids.Add(id)) continue;
            if (apps.Count == 100) throw new ArgumentException("За раз можно добавить до 100 приложений.");
            apps.Add(new AppRow { ID = id, Name = "Приложение по ID " + id });
        }
        return apps;
    }
}
