using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Island.Platform.Personalization;

public static class ThemeSwitch
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool IsDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
    }

    public static void SetDark(bool dark)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        var light = dark ? 0 : 1;
        key.SetValue("AppsUseLightTheme", light, RegistryValueKind.DWord);
        key.SetValue("SystemUsesLightTheme", light, RegistryValueKind.DWord);
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "ImmersiveColorSet", 2, 200, out _);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wParam, string lParam, int flags, int timeout, out IntPtr result);
}
