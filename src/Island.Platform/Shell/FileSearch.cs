using System.Runtime.InteropServices;

namespace Island.Platform.Shell;

/// <summary>
/// Поиск файлов по имени. Сначала спрашивается индекс поиска Windows — он отвечает за десятки
/// миллисекунд и знает все проиндексированные папки. Если индекс выключен или молчит,
/// просматриваются «Рабочий стол», «Документы» и «Загрузки».
/// </summary>
public static class FileSearch
{
    private static bool _indexUnavailable;

    /// <summary>Вызывать из фонового потока: запрос к индексу занимает заметное время.</summary>
    public static IReadOnlyList<string> Find(string query, int limit = 6)
    {
        var text = query.Trim();
        if (text.Length < 2 || text.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return [];

        var found = FromIndex(text, limit);
        return found.Count > 0 ? found : AppCatalog.FindFiles(text, limit);
    }

    private static List<string> FromIndex(string text, int limit)
    {
        var list = new List<string>();
        if (_indexUnavailable)
            return list;

        // Спецсимволы шаблона LIKE и кавычки из запроса убираются — он идёт в текст SQL.
        var safe = new string(text.Where(letter => letter is not ('\'' or '%' or '_' or '[' or ']' or '"')).ToArray()).Trim();
        if (safe.Length < 2)
            return list;

        dynamic? connection = null;
        try
        {
            var type = Type.GetTypeFromProgID("ADODB.Connection");
            if (type is null)
            {
                _indexUnavailable = true;
                return list;
            }

            connection = Activator.CreateInstance(type);
            if (connection is null)
                return list;

            connection.Open("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';");
            var sql = $"SELECT TOP {limit} System.ItemPathDisplay FROM SystemIndex " +
                      $"WHERE scope='file:' AND System.FileName LIKE '%{safe}%' ORDER BY System.DateModified DESC";
            dynamic records = connection.Execute(sql);
            while (!records.EOF)
            {
                if (records.Fields.Item(0).Value is string path && path.Length > 0 && (File.Exists(path) || Directory.Exists(path)))
                    list.Add(path);
                records.MoveNext();
            }

            records.Close();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException or System.Reflection.TargetInvocationException)
        {
            // Служба поиска Windows остановлена или индекс недоступен.
            _indexUnavailable = true;
        }
        finally
        {
            try
            {
                connection?.Close();
            }
            catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
            }
        }

        return list;
    }
}
