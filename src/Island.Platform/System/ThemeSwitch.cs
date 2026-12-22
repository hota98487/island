using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Island.Platform.Personalization;

public static class ThemeSwitch
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool IsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            return true;
        }
    }

    public static void SetDark(bool dark)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key);
            var light = dark ? 0 : 1;
            key.SetValue("AppsUseLightTheme", light, RegistryValueKind.DWord);
            key.SetValue("SystemUsesLightTheme", light, RegistryValueKind.DWord);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            return;
        }

        // Рассылка WM_SETTINGCHANGE может ждать до 200 мс на каждое зависшее окно — уводим с UI-потока.
        _ = Task.Run(() =>
        {
            try
            {
                SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "ImmersiveColorSet", 2, 200, out _);
            }
            catch
            {
            }
        });
    }

    /// <summary>
    /// Событийная подписка на смену системной темы Windows через <c>RegNotifyChangeKeyValue</c>
    /// без периодического опроса реестра и без зависимости от WinForms/WindowsDesktop.
    /// </summary>
    public static IDisposable Watch(Action<bool> onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        return ThemeSubscription.Create(onChanged);
    }

    private sealed class ThemeSubscription : IDisposable
    {
        private const uint RegNotifyChangeLastSet = 0x00000004;
        private const uint RegNotifyThreadAgnostic = 0x10000000;

        private readonly RegistryKey? _key;
        private readonly AutoResetEvent? _signal;
        private readonly object _gate = new();
        private RegisteredWaitHandle? _wait;
        private Action<bool>? _onChanged;
        private bool _lastDark;
        private bool _disposed;

        private ThemeSubscription(RegistryKey? key, AutoResetEvent? signal, Action<bool> onChanged)
        {
            _key = key;
            _signal = signal;
            _onChanged = onChanged;
            _lastDark = IsDark();
        }

        public static ThemeSubscription Create(Action<bool> onChanged)
        {
            RegistryKey? key = null;
            AutoResetEvent? signal = null;
            try
            {
                key = Registry.CurrentUser.OpenSubKey(Key, writable: false);
                if (key is null)
                    return new ThemeSubscription(null, null, onChanged);

                signal = new AutoResetEvent(false);
                var subscription = new ThemeSubscription(key, signal, onChanged);
                if (!subscription.Arm())
                {
                    subscription.Dispose();
                    return new ThemeSubscription(null, null, onChanged);
                }

                subscription._wait = ThreadPool.RegisterWaitForSingleObject(
                    signal,
                    static (state, _) => ((ThemeSubscription)state!).OnSignaled(),
                    subscription,
                    Timeout.Infinite,
                    executeOnlyOnce: false);
                return subscription;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or DllNotFoundException or EntryPointNotFoundException)
            {
                key?.Dispose();
                signal?.Dispose();
                return new ThemeSubscription(null, null, onChanged);
            }
        }

        private void OnSignaled()
        {
            Action<bool>? callback;
            bool dark;
            var changed = false;

            lock (_gate)
            {
                if (_disposed)
                    return;

                Arm();
                callback = _onChanged;
                dark = IsDark();
                if (dark != _lastDark)
                {
                    _lastDark = dark;
                    changed = true;
                }
            }

            if (changed)
                callback?.Invoke(dark);
        }

        private bool Arm()
        {
            if (_disposed || _key is null || _signal is null)
                return false;

            const uint filter = RegNotifyChangeLastSet | RegNotifyThreadAgnostic;
            return RegNotifyChangeKeyValue(_key.Handle, false, filter, _signal.SafeWaitHandle, true) == 0;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _onChanged = null;
                _wait?.Unregister(null);
                _wait = null;
                _key?.Dispose();
                _signal?.Dispose();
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wParam, string lParam, int flags, int timeout, out IntPtr result);
}
