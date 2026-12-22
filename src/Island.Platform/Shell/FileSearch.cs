using System.Runtime.InteropServices;

namespace Island.Platform.Shell;

/// <summary>
/// Поиск файлов по имени. Сначала спрашивается индекс поиска Windows — он отвечает за десятки
/// миллисекунд и знает все проиндексированные папки. Если индекс выключен или молчит,
/// просматриваются «Рабочий стол», «Документы» и «Загрузки».
/// </summary>
public static class FileSearch
{
    private const long IndexRetryCooldownMs = 60_000;
    private static long _retryIndexAfter;

    /// <summary>Вызывать из фонового потока: запрос к индексу занимает заметное время.</summary>
    public static IReadOnlyList<string> Find(string query, int limit = 6, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return [];

        var text = query.Trim();
        if (text.Length < 2 || text.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return [];

        var found = FromIndex(text, limit, ct);
        if (ct.IsCancellationRequested)
            return [];

        return found.Count > 0 ? found : AppCatalog.FindFiles(text, limit);
    }

    private static List<string> FromIndex(string text, int limit, CancellationToken ct)
    {
        var list = new List<string>();
        var now = Environment.TickCount64;
        if (ct.IsCancellationRequested || now < Volatile.Read(ref _retryIndexAfter))
            return list;

        // Убираем кавычки и спецсимволы SQL-шаблона LIKE, но сохраняем «_» — он часто встречается в именах файлов.
        var safe = new string(text.Where(letter => letter is not ('\'' or '%' or '[' or ']' or '"' or ';')).ToArray()).Trim();
        if (safe.Length < 2)
            return list;

        object? connection = null;
        object? records = null;
        try
        {
            var type = Type.GetTypeFromProgID("ADODB.Connection");
            if (type is null)
            {
                Volatile.Write(ref _retryIndexAfter, now + IndexRetryCooldownMs);
                return list;
            }

            connection = Activator.CreateInstance(type);
            if (connection is null)
                return list;

            ((dynamic)connection).Open("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';");
            if (ct.IsCancellationRequested)
                return list;

            var sql = $"SELECT TOP {limit} System.ItemPathDisplay FROM SystemIndex " +
                      $"WHERE scope='file:' AND System.FileName LIKE '%{safe}%' ORDER BY System.DateModified DESC";
            records = ((dynamic)connection).Execute(sql);
            while (!ct.IsCancellationRequested && !(bool)((dynamic)records).EOF)
            {
                object? fields = null;
                object? item = null;
                try
                {
                    fields = ((dynamic)records).Fields;
                    item = ((dynamic)fields).Item(0);
                    if (((dynamic)item).Value is string path && path.Length > 0)
                    {
                        // На сетевых UNC-путях \\server\share File.Exists может висеть 15–30 секунд — пропускаем проверку.
                        if (path.StartsWith(@"\\", StringComparison.Ordinal) || File.Exists(path) || Directory.Exists(path))
                            list.Add(path);
                    }
                }
                finally
                {
                    ReleaseCom(item);
                    ReleaseCom(fields);
                }

                ((dynamic)records).MoveNext();
            }

            Volatile.Write(ref _retryIndexAfter, 0);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException or System.Reflection.TargetInvocationException)
        {
            // Служба поиска Windows остановлена или индекс временно недоступен — повторим через 60 с.
            Volatile.Write(ref _retryIndexAfter, now + IndexRetryCooldownMs);
        }
        finally
        {
            CloseQuietly(records);
            CloseQuietly(connection);
            ReleaseCom(records);
            ReleaseCom(connection);
        }

        return list;
    }

    private static void CloseQuietly(object? com)
    {
        if (com is null)
            return;

        try
        {
            ((dynamic)com).Close();
        }
        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
        }
    }

    private static void ReleaseCom(object? com)
    {
        if (com is not null && Marshal.IsComObject(com))
            Marshal.ReleaseComObject(com);
    }
}
