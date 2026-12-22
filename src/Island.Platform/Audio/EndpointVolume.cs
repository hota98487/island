using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Island.Platform.Audio;

/// <summary>
/// Устройство вывода (или микрофон) по умолчанию: громкость, выключение звука и текущий уровень сигнала.
/// Уровень (пик 0..1) нужен персонажу и жидкой кромке — они качаются под реальную музыку.
/// Смена устройства отслеживается событием ОС (<see cref="IMMNotificationClient"/>) без пересоздания COM-объектов.
/// </summary>
public sealed class EndpointVolume : IDisposable
{
    private const long RetryDelayMs = 2000;

    private static readonly FieldInfo? NAudioEnumeratorField =
        typeof(NAudio.CoreAudioApi.MMDeviceEnumerator).GetField("realEnumerator", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly int _flow;
    private NAudio.CoreAudioApi.MMDeviceEnumerator? _naudioEnumerator;
    private IMMDeviceEnumerator? _enumerator;
    private NotificationClient? _client;
    private IAudioEndpointVolume? _volume;
    private IAudioMeterInformation? _meter;
    private volatile bool _dirty = true;
    private volatile bool _disposed;
    private long _retryAfter;
    private float _lastPeak;

    /// <param name="capture">Истина — микрофон по умолчанию, ложь — устройство вывода.</param>
    public EndpointVolume(bool capture = false) => _flow = capture ? 1 : 0;

    public bool Available
    {
        get
        {
            if (_disposed)
                return false;

            lock (AudioDevices.Gate)
            {
                ResolveLocked();
                return _volume is not null;
            }
        }
    }

    /// <summary>Устройство по умолчанию только что сменили — при следующем обращении взять новое.</summary>
    public void Invalidate()
    {
        _dirty = true;
        Volatile.Write(ref _retryAfter, 0);
    }

    public float GetScalar()
    {
        if (_disposed)
            return 0;

        lock (AudioDevices.Gate)
        {
            ResolveLocked();
            if (_volume is null)
                return 0;

            try
            {
                return _volume.GetMasterVolumeLevelScalar(out var level) == 0 ? level : 0;
            }
            catch (COMException)
            {
                Invalidate();
                return 0;
            }
        }
    }

    public void SetScalar(float level)
    {
        if (_disposed)
            return;

        lock (AudioDevices.Gate)
        {
            ResolveLocked();
            if (_volume is null)
                return;

            try
            {
                var context = Guid.Empty;
                _volume.SetMasterVolumeLevelScalar(Math.Clamp(level, 0, 1), ref context);
            }
            catch (COMException)
            {
                Invalidate();
            }
        }
    }

    public bool GetMute()
    {
        if (_disposed)
            return false;

        lock (AudioDevices.Gate)
        {
            ResolveLocked();
            if (_volume is null)
                return false;

            try
            {
                return _volume.GetMute(out var mute) == 0 && mute;
            }
            catch (COMException)
            {
                Invalidate();
                return false;
            }
        }
    }

    public void SetMute(bool mute)
    {
        if (_disposed)
            return;

        lock (AudioDevices.Gate)
        {
            ResolveLocked();
            if (_volume is null)
                return;

            try
            {
                var context = Guid.Empty;
                _volume.SetMute(mute, ref context);
            }
            catch (COMException)
            {
                Invalidate();
            }
        }
    }

    /// <summary>Пиковый уровень выхода прямо сейчас, 0..1. Ноль, если ничего не играет.</summary>
    public float Peak()
    {
        if (_disposed)
            return 0;

        // Быстрый путь для рендера кадров: если фоновый микшер занял Gate, не тормозим UI-поток.
        if (!_dirty)
        {
            if (!Monitor.TryEnter(AudioDevices.Gate))
                return _lastPeak;

            try
            {
                return ReadPeakLocked();
            }
            finally
            {
                Monitor.Exit(AudioDevices.Gate);
            }
        }

        lock (AudioDevices.Gate)
        {
            ResolveLocked();
            return ReadPeakLocked();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        lock (AudioDevices.Gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _dirty = true;
            _lastPeak = 0;

            ReleaseCom(ref _volume);
            ReleaseCom(ref _meter);

            if (_enumerator is not null)
            {
                if (_client is not null)
                {
                    try
                    {
                        _enumerator.UnregisterEndpointNotificationCallback(_client);
                    }
                    catch (COMException)
                    {
                    }

                    _client = null;
                }

                // _enumerator — интерфейс на COM-объекте NAudio; его освобождает _naudioEnumerator.Dispose().
                _enumerator = null;
            }

            if (_naudioEnumerator is not null)
            {
                try
                {
                    _naudioEnumerator.Dispose();
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException)
                {
                    Debug.WriteLine(ex);
                }

                _naudioEnumerator = null;
            }
        }
    }

    private float ReadPeakLocked()
    {
        if (_disposed || _meter is null)
        {
            _lastPeak = 0;
            return 0;
        }

        try
        {
            var peak = _meter.GetPeakValue(out var value) == 0 ? Math.Clamp(value, 0, 1) : 0;
            _lastPeak = peak;
            return peak;
        }
        catch (COMException)
        {
            // Устройство отключили — при следующем обращении найдём новое.
            Invalidate();
            _lastPeak = 0;
            return 0;
        }
    }

    /// <summary>Переоткрывает интерфейсы устройства по умолчанию только после уведомления ОС или ошибки.</summary>
    private void ResolveLocked()
    {
        if (_disposed || !_dirty)
            return;

        var now = Environment.TickCount64;
        if (_volume is null && now < Volatile.Read(ref _retryAfter))
            return;

        ReleaseCom(ref _volume);
        ReleaseCom(ref _meter);
        _lastPeak = 0;

        IMMDevice? device = null;
        try
        {
            if (_enumerator is null)
            {
                // Один владелец CLSID MMDeviceEnumerator в процессе — NAudio. Свой ComImport-класс с тем же CLSID
                // (или Activator.CreateInstance) заставляет последующие new MMDeviceEnumerator() в NAudio падать
                // с InvalidCastException. Берём COM-объект у NAudio и работаем с ним через свой IUnknown-интерфейс.
                var owner = new NAudio.CoreAudioApi.MMDeviceEnumerator();
                var inner = NAudioEnumeratorField?.GetValue(owner) as IMMDeviceEnumerator
                    ?? throw new InvalidOperationException("NAudio MMDeviceEnumerator: не найден COM-интерфейс перечислителя.");
                _naudioEnumerator = owner;
                _enumerator = inner;
                _client = new NotificationClient(this);
                _enumerator.RegisterEndpointNotificationCallback(_client);
            }

            if (_enumerator.GetDefaultAudioEndpoint(_flow, 1, out device) != 0 || device is null)
            {
                Volatile.Write(ref _retryAfter, now + RetryDelayMs);
                return;
            }

            var volumeId = typeof(IAudioEndpointVolume).GUID;
            if (device.Activate(ref volumeId, 23, IntPtr.Zero, out var volume) == 0)
                _volume = volume as IAudioEndpointVolume;

            var meterId = typeof(IAudioMeterInformation).GUID;
            if (device.Activate(ref meterId, 23, IntPtr.Zero, out var meter) == 0)
                _meter = meter as IAudioMeterInformation;

            _dirty = false;
            Volatile.Write(ref _retryAfter, 0);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
        {
            Debug.WriteLine(ex);
            ReleaseCom(ref _volume);
            ReleaseCom(ref _meter);
            Volatile.Write(ref _retryAfter, now + RetryDelayMs);
        }
        finally
        {
            ReleaseCom(ref device);
        }
    }

    private static void ReleaseCom<T>(ref T? instance) where T : class
    {
        var current = instance;
        instance = null;
        if (current is not null && Marshal.IsComObject(current))
            Marshal.ReleaseComObject(current);
    }

    private sealed class NotificationClient(EndpointVolume owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string deviceId, uint newState)
        {
            owner.Invalidate();
            return 0;
        }

        public int OnDeviceAdded(string deviceId) => 0;

        public int OnDeviceRemoved(string deviceId)
        {
            owner.Invalidate();
            return 0;
        }

        public int OnDefaultDeviceChanged(int dataFlow, int role, string? defaultDeviceId)
        {
            if (dataFlow == owner._flow)
                owner.Invalidate();
            return 0;
        }

        public int OnPropertyValueChanged(string deviceId, PropertyKey key) => 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public int PropertyId;
    }

    [ComImport]
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, uint newState);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int dataFlow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? defaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, PropertyKey key);
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int classContext, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object? instance);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }
}
