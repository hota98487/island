using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Island.Platform.Audio;

public sealed record AudioDevice(string Id, string Name, bool IsDefault);

/// <summary>
/// Устройства вывода звука: список и смена устройства по умолчанию.
/// Официального API для смены нет — используется тот же недокументированный интерфейс
/// IPolicyConfig, которым пользуется панель звука Windows.
/// </summary>
public static class AudioDevices
{
    private static readonly FieldInfo? CollectionComField =
        typeof(MMDeviceCollection).GetField("mmDeviceCollection", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>Последняя ошибка чтения устройств — для самопроверки и подсказки в интерфейсе.</summary>
    public static string? LastError { get; private set; }

    /// <summary>
    /// Обращения к звуку Windows идут по одному: два одновременных первых обращения из разных
    /// потоков ломают друг другу привязку COM-интерфейсов (InvalidCastException).
    /// </summary>
    internal static readonly object Gate = new();

    public static IReadOnlyList<AudioDevice> Outputs()
    {
        lock (Gate)
            return ReadOutputs();
    }

    private static List<AudioDevice> ReadOutputs()
    {
        LastError = null;
        var list = new List<AudioDevice>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? current = null;
            try
            {
                using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                current = defaultDevice.ID;
            }
            catch (COMException)
            {
                // Ни одного устройства вывода.
            }

            var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            try
            {
                var count = endpoints.Count;
                for (var i = 0; i < count; i++)
                {
                    using var device = endpoints[i];
                    list.Add(new AudioDevice(device.ID, device.FriendlyName, device.ID == current));
                }
            }
            finally
            {
                ReleaseCollection(endpoints);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
        {
            LastError = ex.GetType().Name + ": " + ex.Message;
            Debug.WriteLine(ex);
        }

        return list;
    }

    /// <summary>Делает устройство выводом по умолчанию для всех ролей (мультимедиа, связь, системные звуки).</summary>
    public static bool SetDefault(string deviceId)
    {
        lock (Gate)
            return SetDefaultCore(deviceId);
    }

    private static bool SetDefaultCore(string deviceId)
    {
        IPolicyConfig? config = null;
        try
        {
            config = (IPolicyConfig)new PolicyConfigClient();
            var ok = true;
            for (var role = 0; role < 3; role++)
                ok &= config.SetDefaultEndpoint(deviceId, role) == 0;
            return ok;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
        {
            Debug.WriteLine(ex);
            return false;
        }
        finally
        {
            if (config is not null && Marshal.IsComObject(config))
                Marshal.ReleaseComObject(config);
        }
    }

    /// <summary>Переключает вывод на следующее устройство по кругу. Возвращает его либо null, если переключать не на что.</summary>
    public static AudioDevice? SwitchToNext()
    {
        var devices = Outputs();
        if (devices.Count < 2)
            return null;

        var index = 0;
        for (var i = 0; i < devices.Count; i++)
        {
            if (devices[i].IsDefault)
                index = i;
        }

        var next = devices[(index + 1) % devices.Count];
        return SetDefault(next.Id) ? next : null;
    }

    private static void ReleaseCollection(MMDeviceCollection collection)
    {
        var com = CollectionComField?.GetValue(collection);
        if (com is not null && Marshal.IsComObject(com))
            Marshal.ReleaseComObject(com);
    }

    [ComImport]
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient
    {
    }

    /// <summary>Нужен только SetDefaultEndpoint; остальные методы объявлены ради порядка в таблице вызовов.</summary>
    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(IntPtr deviceName, IntPtr format);
        [PreserveSig] int GetDeviceFormat(IntPtr deviceName, int isDefault, IntPtr format);
        [PreserveSig] int ResetDeviceFormat(IntPtr deviceName);
        [PreserveSig] int SetDeviceFormat(IntPtr deviceName, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(IntPtr deviceName, int isDefault, IntPtr defaultPeriod, IntPtr minimumPeriod);
        [PreserveSig] int SetProcessingPeriod(IntPtr deviceName, IntPtr period);
        [PreserveSig] int GetShareMode(IntPtr deviceName, IntPtr mode);
        [PreserveSig] int SetShareMode(IntPtr deviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(IntPtr deviceName, int isFxStore, IntPtr key, IntPtr value);
        [PreserveSig] int SetPropertyValue(IntPtr deviceName, int isFxStore, IntPtr key, IntPtr value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
        [PreserveSig] int SetEndpointVisibility(IntPtr deviceName, int visible);
    }
}
