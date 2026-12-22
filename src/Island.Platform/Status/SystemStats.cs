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

    private readonly object _sync = new();
    private long _idle;
    private long _total;
    private IntPtr _query;
    private IntPtr _counter;
    private bool _gpuFailed;
    private IntPtr _zoneQuery;
    private IntPtr _zoneCounter;
    private bool _zoneFailed;
    private IntPtr _pdhBuffer;
    private int _pdhBufferSize;
    private bool _disposed;

    // Счётчики читаются без аллокаций: имя экземпляра приходит срезом, а не строкой, накопитель
    // по движкам видеокарты переиспользуется между опросами, обработчики создаются один раз.
    private readonly Dictionary<string, double> _engines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double>.AlternateLookup<ReadOnlySpan<char>> _engineLookup;
    private readonly CounterEach _zoneEach;
    private readonly CounterEach _engineEach;
    private double _zoneHottest;

    /// <summary>Обработчик одного экземпляра счётчика: имя приходит срезом, поэтому строку не создаём.</summary>
    private delegate void CounterEach(ReadOnlySpan<char> name, double value);

    public SystemStats()
    {
        _engineLookup = _engines.GetAlternateLookup<ReadOnlySpan<char>>();
        _zoneEach = (_, kelvin) => _zoneHottest = Math.Max(_zoneHottest, kelvin - 273.15);
        _engineEach = AccumulateEngine;
    }

    public StatsSnapshot Current { get; private set; } = StatsSnapshot.Empty;

    /// <summary>Снимает показания. Между вызовами должна пройти хотя бы секунда.</summary>
    /// <param name="withGpu">
    /// Истина — читать ещё загрузку и температуру видеокарты и термозону. Когда ложь —
    /// PDH-запросы сразу закрываются, чтобы не будить спящую дискретную видеокарту ноутбука.
    /// </param>
    public StatsSnapshot Poll(bool withGpu)
    {
        lock (_sync)
        {
            if (_disposed)
                return Current;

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

            if (!withGpu)
            {
                // Закрываем PDH-запросы сразу после ухода со страницы виджетов, чтобы не держать драйвер ГП активным.
                CloseQuery(ref _query, ref _counter);
                CloseQuery(ref _zoneQuery, ref _zoneCounter);
                Current = new StatsSnapshot(cpu, ram, used, all, null);
                return Current;
            }

            Current = new StatsSnapshot(cpu, ram, used, all, ReadGpuLocked(), GpuThermal.Read(), ReadZoneLocked(), Detailed: true);
            return Current;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            CloseQuery(ref _query, ref _counter);
            CloseQuery(ref _zoneQuery, ref _zoneCounter);
            if (_pdhBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_pdhBuffer);
                _pdhBuffer = IntPtr.Zero;
                _pdhBufferSize = 0;
            }
        }
    }

    private static void CloseQuery(ref IntPtr query, ref IntPtr counter)
    {
        if (query != IntPtr.Zero)
        {
            PdhCloseQuery(query);
            query = IntPtr.Zero;
        }

        counter = IntPtr.Zero;
    }

    /// <summary>
    /// Самая горячая термозона ACPI, °C. Счётчик отдаёт кельвины. Зон может не быть совсем
    /// (так на многих ноутбуках и настольных платах) — тогда источник отключается.
    /// </summary>
    private int? ReadZoneLocked()
    {
        if (_zoneFailed)
            return null;

        try
        {
            if (_zoneQuery == IntPtr.Zero)
            {
                if (PdhOpenQuery(null, IntPtr.Zero, out _zoneQuery) != 0
                    || PdhAddEnglishCounter(_zoneQuery, @"\Thermal Zone Information(*)\Temperature", IntPtr.Zero, out _zoneCounter) != 0)
                {
                    CloseQuery(ref _zoneQuery, ref _zoneCounter);
                    _zoneFailed = true;
                    return null;
                }
            }

            if (PdhCollectQueryData(_zoneQuery) != 0)
            {
                CloseQuery(ref _zoneQuery, ref _zoneCounter);
                _zoneFailed = true;
                return null;
            }

            _zoneHottest = 0;
            if (!ReadCountersLocked(_zoneCounter, _zoneEach))
                return null;

            var hottest = _zoneHottest;

            // Зоны-заглушки отдают ноль или значение вне разумного диапазона — их не показываем.
            return hottest is >= 15 and <= 125 ? (int)Math.Round(hottest) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            CloseQuery(ref _zoneQuery, ref _zoneCounter);
            _zoneFailed = true;
            return null;
        }
    }

    /// <summary>Читает все валидные (CStatus == 0 / NEW_DATA) экземпляры счётчика с шаблоном «*».</summary>
    private unsafe bool ReadCountersLocked(IntPtr counter, CounterEach each)
    {
        uint size = 0;
        var status = PdhGetFormattedCounterArray(counter, PdhFormatDouble | PdhNoCap100, ref size, out _, IntPtr.Zero);
        if (status != PdhMoreData || size == 0)
            return false;

        if (_pdhBufferSize < (int)size)
        {
            if (_pdhBuffer != IntPtr.Zero)
                Marshal.FreeHGlobal(_pdhBuffer);
            _pdhBuffer = Marshal.AllocHGlobal((int)size);
            _pdhBufferSize = (int)size;
        }

        if (PdhGetFormattedCounterArray(counter, PdhFormatDouble | PdhNoCap100, ref size, out var count, _pdhBuffer) != 0)
            return false;

        var stride = sizeof(PdhFmtCounterValueItem);
        var valid = 0;
        for (var i = 0; i < count; i++)
        {
            var item = (PdhFmtCounterValueItem*)((byte*)_pdhBuffer + (nint)i * stride);
            // 0 = PDH_CSTATUS_VALID_DATA, 1 = PDH_CSTATUS_NEW_DATA; остальные коды — нет данных или ошибка счётчика.
            if (item->Value.CStatus is not (0u or 1u))
                continue;

            var value = item->Value.DoubleValue;
            if (double.IsNaN(value) || double.IsInfinity(value))
                continue;

            // Имя экземпляра — срез прямо из буфера PDH: строк на каждый счётчик больше не создаём.
            each(ReadName(item->Name), value);
            valid++;
        }

        return valid > 0;
    }

    private static unsafe ReadOnlySpan<char> ReadName(IntPtr name)
    {
        if (name == IntPtr.Zero)
            return default;

        var start = (char*)name;
        var length = 0;
        while (start[length] != '\0')
            length++;

        return new ReadOnlySpan<char>(start, length);
    }

    /// <summary>
    /// Каждый процесс держит по счётчику на каждый «движок» видеокарты (3D, декодирование…).
    /// Загрузка движка — сумма по процессам, загрузка карты — самый занятый движок.
    /// </summary>
    private int? ReadGpuLocked()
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
                    CloseQuery(ref _query, ref _counter);
                    _gpuFailed = true;
                    return null;
                }

                // Счётчику скорости нужны два замера — первый только задаёт точку отсчёта.
                PdhCollectQueryData(_query);
                return null;
            }

            if (PdhCollectQueryData(_query) != 0)
                return null;

            _engines.Clear();
            if (!ReadCountersLocked(_counter, _engineEach))
                return null;

            if (_engines.Count == 0)
                return 0;

            var busiest = 0d;
            foreach (var load in _engines.Values)
                busiest = Math.Max(busiest, load);

            return (int)Math.Round(Math.Clamp(busiest, 0, 100));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            CloseQuery(ref _query, ref _counter);
            _gpuFailed = true;
            return null;
        }
    }

    /// <summary>Складывает загрузку всех процессов одного движка видеокарты.</summary>
    private void AccumulateEngine(ReadOnlySpan<char> name, double value)
    {
        if (value <= 0)
            return;

        var cut = name.IndexOf("luid", StringComparison.OrdinalIgnoreCase);
        var key = cut >= 0 ? name[cut..] : name;

        // Строка заводится только для нового движка: дальше поиск идёт по срезу.
        if (!_engineLookup.TryGetValue(key, out var sum))
        {
            _engines[key.ToString()] = value;
            return;
        }

        _engineLookup[key] = sum + value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public IntPtr Name;
        public PdhFmtCounterValue Value;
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
/// и программная графика (WARP) температуру обычно не сообщает.
/// </summary>
public static class GpuThermal
{
    private const int AdapterTypeInfo = 15; // KMTQAITYPE_ADAPTERTYPE
    private const int AdapterPerfData = 62; // KMTQAITYPE_ADAPTERPERFDATA
    private const int PerfDataSize = 64;
    private const int TemperatureOffset = 56;
    private const int AdapterInfoSize = 20;
    private const uint FlagRenderSupported = 0x01;
    private const uint FlagSoftwareDevice = 0x04;

    private static readonly object Gate = new();
    private static IntPtr _listBuffer;
    private static int _listCapacity;
    private static bool _failed;

    /// <summary>Самая горячая видеокарта, °C, либо null.</summary>
    public static unsafe int? Read()
    {
        if (_failed)
            return null;

        lock (Gate)
        {
            if (_failed)
                return null;

            var openedCount = 0;
            try
            {
                // Первый вызов без буфера сообщает, сколько адаптеров в системе; второй открывает их.
                var request = new EnumAdapters();
                if (D3DKMTEnumAdapters2(ref request) != 0 || request.Count == 0 || request.Count > 256)
                    return null;

                var needed = (int)request.Count * AdapterInfoSize;
                if (_listCapacity < needed)
                {
                    if (_listBuffer != IntPtr.Zero)
                        Marshal.FreeHGlobal(_listBuffer);
                    _listBuffer = Marshal.AllocHGlobal(needed);
                    _listCapacity = needed;
                }

                request.Adapters = _listBuffer;
                if (D3DKMTEnumAdapters2(ref request) != 0)
                    return null;

                openedCount = (int)request.Count;
                byte* perfBuffer = stackalloc byte[PerfDataSize];
                uint adapterType = 0;
                uint hottest = 0;

                for (var i = 0; i < openedCount; i++)
                {
                    var handle = (uint)Marshal.ReadInt32(_listBuffer + i * AdapterInfoSize);
                    if (handle == 0)
                        continue;

                    // Пропускаем программные (Microsoft Basic Render Driver / WARP) и не-рендер адаптеры.
                    adapterType = 0;
                    var typeQuery = new QueryAdapterInfo
                    {
                        Adapter = handle,
                        Type = AdapterTypeInfo,
                        Data = (IntPtr)(&adapterType),
                        Size = sizeof(uint)
                    };
                    if (D3DKMTQueryAdapterInfo(ref typeQuery) == 0
                        && ((adapterType & FlagSoftwareDevice) != 0 || (adapterType & FlagRenderSupported) == 0))
                    {
                        continue;
                    }

                    new Span<byte>(perfBuffer, PerfDataSize).Clear();
                    var perfQuery = new QueryAdapterInfo
                    {
                        Adapter = handle,
                        Type = AdapterPerfData,
                        Data = (IntPtr)perfBuffer,
                        Size = PerfDataSize
                    };
                    if (D3DKMTQueryAdapterInfo(ref perfQuery) == 0)
                        hottest = Math.Max(hottest, *(uint*)(perfBuffer + TemperatureOffset));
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
                // Гарантированно закрываем все открытые D3DKMT_HANDLE даже при исключении в середине цикла.
                for (var i = 0; i < openedCount; i++)
                {
                    var handle = (uint)Marshal.ReadInt32(_listBuffer + i * AdapterInfoSize);
                    if (handle == 0)
                        continue;

                    var close = new CloseAdapter { Adapter = handle };
                    D3DKMTCloseAdapter(ref close);
                }
            }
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
