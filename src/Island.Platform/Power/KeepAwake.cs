using System.Runtime.InteropServices;

namespace Island.Platform.Power;

/// <summary>
/// Режим «Не спать»: пока он включён, Windows не усыпляет компьютер и, если нужно, не гасит экран.
/// Работает через запрос питания (как видеоплееры), поэтому снимается сам, если остров закрыт
/// или упал, и не меняет схему электропитания.
/// </summary>
public sealed class KeepAwake : IDisposable
{
    private const int DisplayRequired = 0;
    private const int SystemRequired = 1;
    private const uint SimpleString = 0x1;

    private readonly object _gate = new();
    private IntPtr _request;
    private bool _display;

    public bool IsOn
    {
        get
        {
            lock (_gate)
                return _request != IntPtr.Zero;
        }
    }

    /// <summary>Когда режим выключится сам. null — пока не выключат.</summary>
    public DateTime? Until { get; private set; }

    /// <param name="duration">На сколько включить. null — без срока.</param>
    /// <param name="keepDisplay">Не гасить и экран тоже.</param>
    public bool Start(TimeSpan? duration, bool keepDisplay, DateTime now)
    {
        lock (_gate)
        {
            StopUnlocked();

            var context = new ReasonContext { Version = 0, Flags = SimpleString, Reason = "Island: режим «Не спать»" };
            var request = PowerCreateRequest(ref context);
            if (request == IntPtr.Zero || request == new IntPtr(-1))
                return false;

            if (!PowerSetRequest(request, SystemRequired))
            {
                CloseHandle(request);
                return false;
            }

            _display = keepDisplay && PowerSetRequest(request, DisplayRequired);
            _request = request;
            Until = duration is { } span && span > TimeSpan.Zero ? now + span : null;
            return true;
        }
    }

    public void Stop()
    {
        lock (_gate)
            StopUnlocked();
    }

    /// <summary>Выключает режим, когда срок вышел. Истина — выключился только что.</summary>
    public bool Poll(DateTime now)
    {
        lock (_gate)
        {
            if (_request == IntPtr.Zero || Until is not { } until || now < until)
                return false;

            StopUnlocked();
            return true;
        }
    }

    public void Dispose() => Stop();

    private void StopUnlocked()
    {
        if (_request == IntPtr.Zero)
            return;

        PowerClearRequest(_request, SystemRequired);
        if (_display)
            PowerClearRequest(_request, DisplayRequired);
        CloseHandle(_request);
        _request = IntPtr.Zero;
        _display = false;
        Until = null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string Reason;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
