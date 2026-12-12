using Microsoft.Win32;

namespace Wayfarer.Windows;

/// <summary>Start-at-login through the per-user Run key. No service, no admin rights.</summary>
public static class AutoStart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "Wayfarer";
    public const string BackgroundArgument = "--background";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool enabled, string? exePath = null)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{exePath ?? Environment.ProcessPath}\" {BackgroundArgument}");
        else key.DeleteValue(ValueName, false);
    }
}
