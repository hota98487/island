using System.Diagnostics;
using System.Runtime;

namespace Island.Platform.Power;

/// <summary>Что дала уборка памяти: сколько заняла и насколько сжалась управляемая куча.</summary>
public readonly record struct TrimResult(double Milliseconds, long HeapBefore, long HeapAfter);

/// <summary>
/// Лёгкая уборка управляемой кучи после длительного простоя без выгрузки рабочего набора
/// (без <c>SetProcessWorkingSetSize</c>, который вызывал каскад page-fault при пробуждении).
/// </summary>
public static class MemoryTrim
{
    /// <param name="deep">
    /// Истина — полная блокирующая сборка всех поколений после длительного простоя (вызывается
    /// из фонового потока, UI не блокирует). Рабочий набор принудительно не выгружается.
    /// Ложь — ничего не делает, оставляя управление памятью сборщику .NET.
    /// </param>
    public static TrimResult Run(bool deep)
    {
        var watch = Stopwatch.StartNew();
        var before = GC.GetTotalMemory(forceFullCollection: false);
        if (deep)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Default, blocking: true);
        }

        var after = GC.GetTotalMemory(forceFullCollection: false);
        return new TrimResult(watch.Elapsed.TotalMilliseconds, before, after);
    }

    /// <summary>Устаревший метод-заглушка: принудительное сжатие рабочего набора отключено.</summary>
    public static bool ReleasePages() => false;
}
