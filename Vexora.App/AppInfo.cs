using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
namespace Vexora.App;

/// <summary>Read-only facts shown in Preferences > Advanced.</summary>
public static class AppInfo
{
    public static string Version =>
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "unknown";

    public static string ExePath => Environment.ProcessPath ?? "unknown";
    public static string InstallFolder => AppContext.BaseDirectory;
    public static string Runtime => RuntimeInformation.FrameworkDescription;
    public static string Platform => $"{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})";

    /// <summary>LibVLC version, read from the libvlc.dll that ships with the app. Falls back to "not found".</summary>
    public static string EngineVersion
    {
        get
        {
            try
            {
                var dll = Directory.EnumerateFiles(AppContext.BaseDirectory, "libvlc.dll", SearchOption.AllDirectories).FirstOrDefault();
                if (dll == null) return "LibVLC (version not found)";
                var v = FileVersionInfo.GetVersionInfo(dll);
                var ver = string.IsNullOrWhiteSpace(v.ProductVersion) ? v.FileVersion : v.ProductVersion;
                return "LibVLC " + ver;
            }
            catch { return "LibVLC (version not found)"; }
        }
    }
}

/// <summary>"Start with Windows" through the per-user Run key. No admin rights, no services, no scheduled tasks.</summary>
public static class StartupRegistration
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "VEXORA";

    public static bool IsRegistered()
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(KeyPath); return k?.GetValue(ValueName) != null; }
        catch { return false; }
    }

    /// <summary>Adds (enable) or removes (disable) the startup entry. Disabling always removes it, so nothing is left behind.</summary>
    public static bool Apply(bool enable, out string error)
    {
        error = "";
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true) ?? Registry.CurrentUser.CreateSubKey(KeyPath);
            if (k == null) { error = "Could not open the Windows startup list."; return false; }
            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe) || string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
                { error = "Start with Windows only works when VEXORA runs from its own Vexora.exe (a published or installed copy)."; return false; }
                var wanted = "\"" + exe + "\"";
                if (!string.Equals(k.GetValue(ValueName) as string, wanted, StringComparison.OrdinalIgnoreCase)) k.SetValue(ValueName, wanted);
            }
            else if (k.GetValue(ValueName) != null) k.DeleteValue(ValueName, false);
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }
}
