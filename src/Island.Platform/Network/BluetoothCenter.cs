using System.Diagnostics;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace Island.Platform.Network;

public sealed record BluetoothDeviceInfo(string Name, bool Connected);

/// <summary>Радиомодуль Bluetooth и сопряжённые устройства (классические и с низким энергопотреблением).</summary>
public static class BluetoothCenter
{
    private const string ConnectedProperty = "System.Devices.Aep.IsConnected";

    /// <summary>null — модуля нет или доступ к нему закрыт.</summary>
    public static async Task<bool?> IsOnAsync()
    {
        try
        {
            var radio = await FindAsync().ConfigureAwait(false);
            return radio is null ? null : radio.State == RadioState.On;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return null;
        }
    }

    public static async Task<bool> SetAsync(bool on)
    {
        try
        {
            var radio = await FindAsync().ConfigureAwait(false);
            if (radio is null)
                return false;
            return await radio.SetStateAsync(on ? RadioState.On : RadioState.Off) == RadioAccessStatus.Allowed;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return false;
        }
    }

    /// <summary>Сопряжённые устройства (дедуплицированы по идентификатору): подключённые идут первыми.</summary>
    public static async Task<IReadOnlyList<BluetoothDeviceInfo>> DevicesAsync()
    {
        var found = new Dictionary<string, (string Name, bool Connected)>(StringComparer.OrdinalIgnoreCase);
        foreach (var selector in new[] { BluetoothDevice.GetDeviceSelectorFromPairingState(true), BluetoothLEDevice.GetDeviceSelectorFromPairingState(true) })
        {
            try
            {
                var devices = await DeviceInformation.FindAllAsync(selector, [ConnectedProperty]);
                foreach (var device in devices)
                {
                    if (string.IsNullOrWhiteSpace(device.Name))
                        continue;

                    var id = string.IsNullOrWhiteSpace(device.Id) ? device.Name : device.Id;
                    var connected = device.Properties.TryGetValue(ConnectedProperty, out var value) && value is true;
                    if (found.TryGetValue(id, out var known))
                        found[id] = (known.Name, known.Connected || connected);
                    else
                        found[id] = (device.Name.Trim(), connected);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
        }

        return found.Values
            .Select(item => new BluetoothDeviceInfo(item.Name, item.Connected))
            .OrderByDescending(device => device.Connected)
            .ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static async Task<Radio?> FindAsync()
    {
        var access = await Radio.RequestAccessAsync();
        if (access != RadioAccessStatus.Allowed)
            return null;

        var radios = await Radio.GetRadiosAsync();
        return radios.FirstOrDefault(radio => radio.Kind == RadioKind.Bluetooth);
    }
}
