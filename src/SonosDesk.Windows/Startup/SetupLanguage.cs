using System;
using Microsoft.Win32;

namespace SonosDesk.Windows.Startup;

/// <summary>
/// The language picked in the installer (installer/SonosDesk.iss writes it on a fresh install).
/// The app takes it once on its next start and removes it, so a later choice in the settings wins.
/// </summary>
public static class SetupLanguage
{
    private const string KeyPath = @"Software\SonosDesk";
    private const string ValueName = "SetupLanguage";

    public static string? Take()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
            if (key?.GetValue(ValueName) is not string value)
            {
                return null;
            }

            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return null;
        }
    }
}
