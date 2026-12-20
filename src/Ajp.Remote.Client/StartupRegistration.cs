using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Ajp.Remote.Client;

/// <summary>
/// Opt-in start at sign-in, for the current Windows user only: a copy of the app in the user's own folder and one
/// entry in the "Run" key, visible in the Task Manager. No service, no elevation.
/// </summary>
internal static class StartupRegistration
{
    public const string BackgroundArgument = "--background";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DeskLume";

    private static readonly string InstalledPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DeskLume", "DeskLume.exe");

    // Names used before the product was renamed.
    private const string LegacyValueName = "AJP Remote";

    private static readonly string LegacyInstalledPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "AJP Remote", "AJP-Remote.exe");

    private static string Command => $"\"{InstalledPath}\" {BackgroundArgument}";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return string.Equals(key?.GetValue(ValueName) as string, Command, StringComparison.OrdinalIgnoreCase) ||
                    key?.GetValue(LegacyValueName) is string;
            }
            catch (Exception exception) when (IsAccessFailure(exception))
            {
                return false;
            }
        }
    }

    /// <summary>Also replaces an older installed copy with the version that is running.</summary>
    public static bool TryEnable()
    {
        try
        {
            InstallCopy();
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            key.SetValue(ValueName, Command);
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            TryDeleteFile(LegacyInstalledPath);
            return true;
        }
        catch (Exception exception) when (IsAccessFailure(exception))
        {
            return false;
        }
    }

    public static bool TryDisable()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            {
                key?.DeleteValue(ValueName, throwOnMissingValue: false);
                key?.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception exception) when (IsAccessFailure(exception))
        {
            return false;
        }

        TryDeleteFile(InstalledPath);
        TryDeleteFile(LegacyInstalledPath);
        return true;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (IsAccessFailure(exception))
        {
            // In use by a running copy: the file stays, but nothing starts it anymore.
        }
    }

    private static void InstallCopy()
    {
        var current = Environment.ProcessPath ?? throw new IOException("Unknown executable path.");
        if (string.Equals(current, InstalledPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(InstalledPath)!);
        var temporary = InstalledPath + ".tmp";
        try
        {
            using (var source = new FileStream(current, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var target = new FileStream(temporary, FileMode.Create, FileAccess.Write))
            {
                source.CopyTo(target);
            }

            File.Move(temporary, InstalledPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static bool IsAccessFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException;
}
