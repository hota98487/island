using System.Runtime.InteropServices;

namespace Island.Platform.Audio;

/// <summary>
/// Устройство вывода по умолчанию: громкость, выключение звука и текущий уровень сигнала.
/// Уровень (пик 0..1) нужен персонажу и жидкой кромке — они качаются под реальную музыку.
/// </summary>
public sealed class EndpointVolume
{
    private IAudioEndpointVolume? _volume;
    private IAudioMeterInformation? _meter;
    private long _resolvedAt;

    public bool Available
    {
        get
        {
            Resolve();
            return _volume is not null;
        }
    }

    /// <summary>Устройство по умолчанию только что сменили — при следующем обращении взять новое.</summary>
    public void Invalidate()
    {
        _volume = null;
        _meter = null;
        _resolvedAt = 0;
    }

    public float GetScalar()
    {
        Resolve();
        if (_volume is null || _volume.GetMasterVolumeLevelScalar(out var level) != 0)
            return 0;
        return level;
    }

    public void SetScalar(float level)
    {
        Resolve();
        if (_volume is null)
            return;
        var context = Guid.Empty;
        _volume.SetMasterVolumeLevelScalar(Math.Clamp(level, 0, 1), ref context);
    }

    public bool GetMute()
    {
        Resolve();
        if (_volume is null || _volume.GetMute(out var mute) != 0)
            return false;
        return mute;
    }

    public void SetMute(bool mute)
    {
        Resolve();
        if (_volume is null)
            return;
        var context = Guid.Empty;
        _volume.SetMute(mute, ref context);
    }

    /// <summary>Пиковый уровень выхода прямо сейчас, 0..1. Ноль, если ничего не играет.</summary>
    public float Peak()
    {
        Resolve();
        if (_meter is null)
            return 0;

        try
        {
            return _meter.GetPeakValue(out var peak) == 0 ? Math.Clamp(peak, 0, 1) : 0;
        }
        catch (COMException)
        {
            // Устройство отключили — при следующем обращении найдём новое.
            _resolvedAt = 0;
            return 0;
        }
    }

    /// <summary>
    /// Устройство по умолчанию меняется (подключили наушники), поэтому раз в несколько секунд
    /// интерфейсы запрашиваются заново.
    /// </summary>
    private void Resolve()
    {
        var now = Environment.TickCount64;
        if (_volume is not null && now - _resolvedAt < 4000)
            return;

        _resolvedAt = now;
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out var device) != 0 || device is null)
            {
                _volume = null;
                _meter = null;
                return;
            }

            var volumeId = typeof(IAudioEndpointVolume).GUID;
            device.Activate(ref volumeId, 23, IntPtr.Zero, out var volume);
            _volume = volume as IAudioEndpointVolume;

            var meterId = typeof(IAudioMeterInformation).GUID;
            device.Activate(ref meterId, 23, IntPtr.Zero, out var meter);
            _meter = meter as IAudioMeterInformation;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            _volume = null;
            _meter = null;
        }
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int classContext, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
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
