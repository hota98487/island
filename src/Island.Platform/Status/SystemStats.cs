using System.Runtime.InteropServices;

namespace Island.Platform.Status;

/// <param name="Cpu">Загрузка процессора, %.</param>
/// <param name="Ram">Занято памяти, %.</param>
/// <param name="Gpu">Загрузка видеокарты, % — null, если счётчик недоступен или не запрашивался.</param>
/// <param name="GpuTemperature">Температура видеокарты, °C — null, если драйвер её не сообщает или она не запрашивалась.</param>
/// <param name="Detailed">Истина — видеокарта и температура в этом замере запрашивались.</param>
/// <param name="ZoneTemperature">Температура системной термозоны (обычно процессор или плата), °C — null, если Windows её не отдаёт.</param>
public sealed record StatsSnapshot(int Cpu, int Ram, double RamUsedGb, double RamTotalGb, int? Gpu, int? GpuTemperature = null, int? ZoneTemperature = null, bool Detailed = false)
{
    public static readonly StatsSnapshot Empty = new(0, 0, 0, 0, null);
}

/// <summary>
/// Загрузка процессора, памяти и видеокарты. Процессор считается по разнице системных времён
/// между опросами, видеокарта — по тем же счётчикам «GPU Engine», что и в диспетчере задач.
/// Температура берётся из двух источников, которым не нужны права администратора: видеокарта —
/// у графического ядра Windows (то же число показывает диспетчер задач), система — из счётчика
/// «Thermal Zone Information». Датчик ядер процессора без драйвера производителя Windows не отдаёт,
/// поэтому на части компьютеров температуры нет вовсе — тогда поля остаются пустыми.
/// </summary>
public sealed class SystemStats : IDisposable
{
    private const uint PdhFormatDouble = 0x00000200;
    private const uint PdhNoCap100 = 0x00008000;
    private const int PdhMoreData = unchecked((int)0x800007D2);

    private long _idle;
    private long _total;
    private IntPtr _query;
    private IntPtr _counter;
    private bool _gpuFailed;
    private IntPtr _zoneQuery;
    private IntPtr _zoneCounter;
    private bool _zoneFailed;

    public StatsSnapshot Current { get; private set; } = StatsSnapshot.Empty;

    /// <summary>Снимает показания. Между вызовами должна пройти хотя бы секунда.</summary>
    /// <param name="withGpu">
    /// Истина — читать ещё загрузку и температуру видеокарты и термозону. Это делается, только пока
    /// на них смотрят: постоянный опрос не давал бы дискретной видеокарте ноутбука уснуть.
    /// </param>
    public StatsSnapshot Poll(bool withGpu)
    {
        var cpu = Current.Cpu;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            // Время ядра уже включает простой.
            var total = kernel + user;
            var deltaTotal = total - _total;
            var deltaIdle = idle - _idle;
            if (_total != 0 && deltaTotal > 0)
                cpu = (int)Math.Round(Math.Clamp(100.0 * (deltaTotal - deltaIdle) / deltaTotal, 0, 100));
            _idle = idle;
            _total = total;
        }

        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        var ram = 0;
        double used = 0, all = 0;
        if (GlobalMemoryStatusEx(ref memory))
        {
            const double gigabyte = 1024d * 1024d * 1024d;
            all = memory.TotalPhysical / gigabyte;
            used = (memory.TotalPhysical - memory.AvailablePhysical) / gigabyte;
            ram = (int)memory.MemoryLoad;
        }

        Current = withGpu
            ? new StatsSnapshot(cpu, ram, used, all, ReadGpu(), GpuThermal.Read(), ReadZone(), Detailed: true)
            : new StatsSnapshot(cpu, ram, used, all, null);
        return Current;
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero)
            PdhCloseQuery(_query);
        if (_zoneQuery != IntPtr.Zero)
            PdhCloseQuery(_zoneQuery);
        _query = IntPtr.Zero;
        _zoneQuery = IntPtr.Zero;
    }

    /// <summary>
    /// Самая горячая термозона ACPI, °C. Счётчик отдаёт кельвины. Зон может не быть совсем
    /// (так на многих ноутбуках и настольных платах) — тогда источник отключается.
    /// </summary>
    private int? ReadZone()
    {
        if (_zoneFailed)
            return null;

        try
        {
            if (_zoneQuery == IntPtr.Zero
                && (PdhOpenQuery(null, IntPtr.Zero, out _zoneQuery) != 0
                    || PdhAddEnglishCounter(_zoneQuery, @"\Thermal Zone Information(*)\Temperature", IntPtr.Zero, out _zoneCounter) != 0))
            {
                _zoneFailed = true;
                return null;
            }

            if (PdhCollectQueryData(_zoneQuery) != 0)
            {
                _zoneFailed = true;
                return null;
            }

            double hottest = 0;
            if (!ReadCounters(_zoneCounter, (_, kelvin) => hottest = Math.Max(hottest, kelvin - 273.15)))
                return null;

            // Зоны-заглушки отдают ноль или значение вне разумного диапазона — их не показываем.
            return hottest is >= 15 and <= 125 ? (int)Math.Round(hottest) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or AccessViolationException)
        {
            _zoneFailed = true;
            return null;
        }
    }

    /// <summary>Читает все экземпляры счётчика с шаблоном «*». Ложь — данных нет.</summary>
    private static bool ReadCounters(IntPtr counter, Action<string, double> each)
    {
        uint size = 0;
        var status = PdhGetFormattedCounterArray(counter, PdhFormatDouble | PdhNoCap100, ref size, out _, IntPtr.Zero);
        if (status != PdhMoreData || size == 0)
            return false;

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(counter, PdhFormatDouble | PdhNoCap100, ref size, out var count, buffer) != 0)
                return false;

            // Элемент: указатель на имя (8), статус (4), выравнивание (4), значение double (8).
            const int itemSize = 24;
            for (var i = 0; i < count; i++)
            {
                var item = buffer + i * itemSize;
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "";
                var value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + 16));
                if (!double.IsNaN(value))
                    each(name, value);
            }

            return count > 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Каждый процесс держит по счётчику на каждый «движок» видеокарты (3D, декодирование…).
    /// Загрузка движка — сумма по процессам, загрузка карты — самый занятый движок.
    /// </summary>
    private int? ReadGpu()
    {
        if (_gpuFailed)
            return null;

        try
        {
            if (_query == IntPtr.Zero)
            {
                if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0
                    || PdhAddEnglishCounter(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _counter) != 0)
                {
                    _gpuFailed = true;
                    return null;
                }

                // Счётчику скорости нужны два замера — первый только задаёт точку отсчёта.
                PdhCollectQueryData(_query);
                return null;
            }

            if (PdhCollectQueryData(_query) != 0)
                return null;

            var engines = new Dictionary<string, double>();
            var read = ReadCounters(_counter, (name, value) =>
            {
                if (value <= 0)
                    return;

                var cut = name.IndexOf("luid", StringComparison.OrdinalIgnoreCase);
                var key = cut >= 0 ? name[cut..] : name;
                engines[key] = engines.GetValueOrDefault(key) + value;
            });
            if (!read)
                return null;

            return engines.Count == 0 ? 0 : (int)Math.Round(Math.Clamp(engines.Values.Max(), 0, 100));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or AccessViolationException)
        {
            _gpuFailed = true;
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQuery(string? source, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern int PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static extern int PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll")]
    private static extern int PdhCloseQuery(IntPtr query);
}

/// <summary>
/// Температура видеокарты из графического ядра Windows (D3DKMT) — тот же источник, что у
/// диспетчера задач. Работает без прав администратора и без утилит производителя; встроенная
/// графика температуру обычно не сообщает.
/// </summary>
public static class GpuThermal
{
    private const int AdapterPerfData = 62; // KMTQAITYPE_ADAPTERPERFDATA
    private const int PerfDataSize = 64;
    private const int TemperatureOffset = 56;
    private const int AdapterInfoSize = 20;

    private static bool _failed;

    /// <summary>Самая горячая видеокарта, °C, либо null.</summary>
    public static int? Read()
    {
        if (_failed)
            return null;

        var list = IntPtr.Zero;
        var data = IntPtr.Zero;
        try
        {
            // Первый вызов без буфера сообщает, на сколько адаптеров готовить место (с запасом,
            // обычно несколько десятков), второй открывает их и возвращает настоящее число.
            var request = new EnumAdapters();
            if (D3DKMTEnumAdapters2(ref request) != 0 || request.Count == 0 || request.Count > 256)
                return null;

            list = Marshal.AllocHGlobal((int)request.Count * AdapterInfoSize);
            request.Adapters = list;
            if (D3DKMTEnumAdapters2(ref request) != 0)
                return null;

            data = Marshal.AllocHGlobal(PerfDataSize);
            uint hottest = 0;
            for (var i = 0; i < request.Count; i++)
            {
                var handle = (uint)Marshal.ReadInt32(list + i * AdapterInfoSize);
                if (handle == 0)
                    continue;

                for (var offset = 0; offset < PerfDataSize; offset += 8)
                    Marshal.WriteInt64(data, offset, 0);

                var query = new QueryAdapterInfo { Adapter = handle, Type = AdapterPerfData, Data = data, Size = PerfDataSize };
                if (D3DKMTQueryAdapterInfo(ref query) == 0)
                    hottest = Math.Max(hottest, (uint)Marshal.ReadInt32(data + TemperatureOffset));

                var close = new CloseAdapter { Adapter = handle };
                D3DKMTCloseAdapter(ref close);
            }

            // Значение в десятых долях градуса; ноль — драйвер температуру не сообщает.
            var celsius = hottest / 10.0;
            return celsius is >= 5 and <= 130 ? (int)Math.Round(celsius) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _failed = true;
            return null;
        }
        finally
        {
            if (list != IntPtr.Zero)
                Marshal.FreeHGlobal(list);
            if (data != IntPtr.Zero)
                Marshal.FreeHGlobal(data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumAdapters
    {
        public uint Count;
        public IntPtr Adapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo
    {
        public uint Adapter;
        public int Type;
        public IntPtr Data;
        public uint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CloseAdapter
    {
        public uint Adapter;
    }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTEnumAdapters2(ref EnumAdapters request);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo request);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref CloseAdapter request);
}
