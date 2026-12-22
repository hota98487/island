using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Island.Platform.Privacy;

/// <summary>
/// Микрофон и камера по журналу CapabilityAccessManager:
/// если LastUsedTimeStart новее LastUsedTimeStop, устройство считается занятым.
/// Реестр отслеживается через RegNotifyChangeKeyValue и читается вне потока интерфейса,
/// а непакетные программы дополнительно сверяются со списком живых процессов.
/// </summary>
public sealed class PrivacyWatch : IDisposable
{
    private const string ConsentRoot = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\";
    private const long ActiveRecheckMs = 6_000;

    private readonly RegistrySubtreeWatcher? _micWatcher;
    private readonly RegistrySubtreeWatcher? _camWatcher;
    private int _dirty = 1;
    private int _busy;
    private long _lastScanTicks;
    private bool _micUnknown;
    private bool _cameraUnknown;
    private bool _disposed;

    public PrivacyWatch()
    {
        _micWatcher = RegistrySubtreeWatcher.TryCreate(ConsentRoot + "microphone", MarkDirty);
        _camWatcher = RegistrySubtreeWatcher.TryCreate(ConsentRoot + "webcam", MarkDirty);
    }

    public bool MicrophoneInUse => MicrophoneApps.Count > 0 || _micUnknown;

    public bool CameraInUse => CameraApps.Count > 0 || _cameraUnknown;

    /// <summary>Программы, которые сейчас пишут звук с микрофона.</summary>
    public IReadOnlyList<string> MicrophoneApps { get; private set; } = [];

    /// <summary>Программы, которые сейчас снимают камерой.</summary>
    public IReadOnlyList<string> CameraApps { get; private set; } = [];

    public event EventHandler? Changed;

    /// <summary>Программа только что включила микрофон (true) или камеру (false).</summary>
    public event Action<string, bool>? Started;

    public void Poll()
    {
        if (_disposed)
            return;

        var now = Environment.TickCount64;
        var hasWatchers = _micWatcher is not null && _camWatcher is not null;
        var active = MicrophoneInUse || CameraInUse;
        var dueForActiveCheck = active && now - _lastScanTicks >= ActiveRecheckMs;

        if (hasWatchers && Volatile.Read(ref _dirty) == 0 && !dueForActiveCheck)
            return;

        if (Interlocked.Exchange(ref _busy, 1) == 1)
            return;

        Interlocked.Exchange(ref _dirty, 0);
        _lastScanTicks = now;

        var context = SynchronizationContext.Current;
        if (context is null)
        {
            // Консоль / самопроверка без UI-контекста: обновляем синхронно.
            try
            {
                Apply(Scan());
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }

            return;
        }

        Task.Run(() =>
        {
            Snapshot result;
            try
            {
                result = Scan();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                Interlocked.Exchange(ref _busy, 0);
                return;
            }

            context.Post(_ =>
            {
                try
                {
                    if (!_disposed)
                        Apply(result);
                }
                finally
                {
                    Interlocked.Exchange(ref _busy, 0);
                }
            }, null);
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _micWatcher?.Dispose();
        _camWatcher?.Dispose();
    }

    private void MarkDirty() => Interlocked.Exchange(ref _dirty, 1);

    private void Apply(Snapshot next)
    {
        var micBefore = MicrophoneApps;
        var camBefore = CameraApps;
        var micInUseBefore = MicrophoneInUse;
        var camInUseBefore = CameraInUse;

        MicrophoneApps = next.MicApps;
        _micUnknown = next.MicUnknown;
        CameraApps = next.CamApps;
        _cameraUnknown = next.CamUnknown;

        foreach (var app in MicrophoneApps.Except(micBefore, StringComparer.CurrentCultureIgnoreCase))
            Started?.Invoke(app, true);
        foreach (var app in CameraApps.Except(camBefore, StringComparer.CurrentCultureIgnoreCase))
            Started?.Invoke(app, false);

        var same = micInUseBefore == MicrophoneInUse
            && camInUseBefore == CameraInUse
            && SameList(micBefore, MicrophoneApps)
            && SameList(camBefore, CameraApps);
        if (!same)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    private static Snapshot Scan()
    {
        HashSet<string>? runningProcesses = null;
        var (micApps, micUnknown) = AppsInUse("microphone", ref runningProcesses);
        var (camApps, camUnknown) = AppsInUse("webcam", ref runningProcesses);
        return new Snapshot(micApps, micUnknown, camApps, camUnknown);
    }

    /// <summary>
    /// Кто занял устройство. Записи о программах из Store лежат прямо под ключом устройства,
    /// о классических — под NonPackaged, где путь к файлу записан через «#» вместо «\».
    /// Второе значение — устройство занято, но программу определить не удалось.
    /// </summary>
    private static (IReadOnlyList<string> Apps, bool Unknown) AppsInUse(string capability, ref HashSet<string>? runningProcesses)
    {
        var root = ConsentRoot + capability;
        RegistryKey? key;
        try
        {
            key = Registry.CurrentUser.OpenSubKey(root);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            return ([], false);
        }

        if (key is null)
            return ([], false);

        using (key)
        {
            var names = new List<string>();
            var unknown = PairInUse(key);
            string[] children;
            try
            {
                children = key.GetSubKeyNames();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
            {
                return ([], unknown);
            }

            foreach (var child in children)
            {
                RegistryKey? sub;
                try
                {
                    sub = key.OpenSubKey(child);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
                {
                    continue;
                }

                if (sub is null)
                    continue;

                using (sub)
                {
                    if (child.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] programs;
                        try
                        {
                            programs = sub.GetSubKeyNames();
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
                        {
                            continue;
                        }

                        foreach (var program in programs)
                        {
                            RegistryKey? entry;
                            try
                            {
                                entry = sub.OpenSubKey(program);
                            }
                            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
                            {
                                continue;
                            }

                            if (entry is null)
                                continue;

                            using (entry)
                            {
                                if (!PairInUse(entry))
                                    continue;

                                var decoded = DecodeRegistryPath(program);
                                // Сверяем с живыми процессами: упавшее приложение может не записать LastUsedTimeStop.
                                var processName = Path.GetFileNameWithoutExtension(decoded);
                                if (!string.IsNullOrWhiteSpace(processName))
                                {
                                    runningProcesses ??= GetRunningProcessNames();
                                    if (runningProcesses.Count > 0 && !runningProcesses.Contains(processName))
                                        continue;
                                }

                                names.Add(FromPath(decoded));
                            }
                        }
                    }
                    else if (PairInUse(sub))
                    {
                        names.Add(FromPackage(child));
                    }
                }
            }

            var list = names.Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
            return (list, unknown && list.Count == 0);
        }
    }

    private static string DecodeRegistryPath(string encoded)
    {
        // В NonPackaged разделители пути «\» закодированы как «#» (возможны длинные пути вида «##?#C:#...»).
        var path = encoded.Replace('#', Path.DirectorySeparatorChar);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];
        return path;
    }

    private static string FromPath(string decodedPath)
    {
        return Audio.AppVolumes.NameOf(0, decodedPath);
    }

    /// <summary>«Microsoft.WindowsCamera_8wekyb3d8bbwe» → «WindowsCamera».</summary>
    private static string FromPackage(string family)
    {
        var name = family.Split('_')[0];
        var dot = name.LastIndexOf('.');
        return dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..] : name;
    }

    private static bool PairInUse(RegistryKey key)
    {
        var start = ReadTime(key, "LastUsedTimeStart");
        var stop = ReadTime(key, "LastUsedTimeStop");
        return start > 0 && start > stop;
    }

    private static long ReadTime(RegistryKey key, string name)
    {
        object? value;
        try
        {
            value = key.GetValue(name);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or ObjectDisposedException)
        {
            return 0;
        }

        return value switch
        {
            long number => number,
            int number => number,
            byte[] bytes when bytes.Length >= 8 => BitConverter.ToInt64(bytes, 0),
            _ => 0
        };
    }

    /// <summary>
    /// Сверка со списком живых процессов нужна только чтобы отсеять упавшую программу, которая
    /// не записала LastUsedTimeStop. Перечисление всех процессов системы — самая дорогая часть
    /// сканирования, поэтому список обновляется не чаще раза в три секунды, а каждому
    /// сканированию отдаётся своя копия.
    /// </summary>
    private static readonly List<string> ProcessCache = [];
    private static readonly Lock ProcessGate = new();
    private static long _processCacheTicks;

    private static HashSet<string> GetRunningProcessNames()
    {
        lock (ProcessGate)
        {
            var now = Environment.TickCount64;
            if (now - _processCacheTicks >= 3_000)
            {
                ProcessCache.Clear();
                try
                {
                    foreach (var process in Process.GetProcesses())
                    {
                        try
                        {
                            if (!string.IsNullOrEmpty(process.ProcessName))
                                ProcessCache.Add(process.ProcessName);
                        }
                        catch
                        {
                        }
                        finally
                        {
                            process.Dispose();
                        }
                    }
                }
                catch
                {
                }

                _processCacheTicks = now;
            }

            return new HashSet<string>(ProcessCache, StringComparer.OrdinalIgnoreCase);
        }
    }

    private static bool SameList(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
            return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (!left[i].Equals(right[i], StringComparison.CurrentCultureIgnoreCase))
                return false;
        }

        return true;
    }

    private sealed record Snapshot(IReadOnlyList<string> MicApps, bool MicUnknown, IReadOnlyList<string> CamApps, bool CamUnknown);

    private sealed class RegistrySubtreeWatcher : IDisposable
    {
        private const uint RegNotifyChangeName = 0x00000001;
        private const uint RegNotifyChangeLastSet = 0x00000004;
        private const uint RegNotifyThreadAgnostic = 0x10000000;

        private readonly RegistryKey _key;
        private readonly AutoResetEvent _signal;
        private readonly Action _onChanged;
        private readonly object _gate = new();
        private RegisteredWaitHandle? _wait;
        private bool _disposed;

        private RegistrySubtreeWatcher(RegistryKey key, Action onChanged)
        {
            _key = key;
            _onChanged = onChanged;
            _signal = new AutoResetEvent(false);
        }

        public static RegistrySubtreeWatcher? TryCreate(string subKeyPath, Action onChanged)
        {
            RegistryKey? key = null;
            try
            {
                key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
                if (key is null)
                    return null;

                var watcher = new RegistrySubtreeWatcher(key, onChanged);
                if (!watcher.Arm())
                {
                    watcher.Dispose();
                    return null;
                }

                watcher._wait = ThreadPool.RegisterWaitForSingleObject(
                    watcher._signal,
                    static (state, _) => ((RegistrySubtreeWatcher)state!).OnSignaled(),
                    watcher,
                    Timeout.Infinite,
                    executeOnlyOnce: false);
                return watcher;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or DllNotFoundException or EntryPointNotFoundException)
            {
                key?.Dispose();
                return null;
            }
        }

        private void OnSignaled()
        {
            _onChanged();
            lock (_gate)
            {
                if (!_disposed)
                    Arm();
            }
        }

        private bool Arm()
        {
            if (_disposed)
                return false;

            const uint filter = RegNotifyChangeName | RegNotifyChangeLastSet | RegNotifyThreadAgnostic;
            return RegNotifyChangeKeyValue(_key.Handle, true, filter, _signal.SafeWaitHandle, true) == 0;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _wait?.Unregister(null);
                _wait = null;
                _key.Dispose();
                _signal.Dispose();
            }
        }

        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(
            SafeRegistryHandle hKey,
            [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
            uint dwNotifyFilter,
            SafeWaitHandle hEvent,
            [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);
    }
}
