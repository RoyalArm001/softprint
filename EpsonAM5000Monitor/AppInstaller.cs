using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace EpsonAM5000Monitor;

internal static class AppInstaller
{
    public const string StopEventName = @"Local\EpsonAM5000Monitor_StopEvent";
    private const string InstalledFolderName = "Application";
    private const string ShortcutName = "Epson Printer Monitor.lnk";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "EpsonAM5000Monitor";
    private const string ServiceManifestName = "service.json";
    private const string ServiceLauncherName = "start-service.cmd";

    public static bool DesktopShortcutCreated { get; private set; }

    public static string GetInstalledExecutablePath()
    {
        AppStorage.Ensure();
        return Path.Combine(AppStorage.DirectoryPath, InstalledFolderName, Path.GetFileName(Application.ExecutablePath));
    }

    public static bool IsUpdateAvailable(string sourcePath, string installedPath) =>
        !PathsEqual(sourcePath, installedPath)
        && File.Exists(installedPath)
        && IsNewerVersion(sourcePath, installedPath);

    public static void InstallUpdateFromSource(string sourcePath, string installedPath)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException(AppText.Pick("Նոր ծրագրի ֆայլը չգտնվեց։", "The new application file was not found."), sourcePath);
        Directory.CreateDirectory(Path.GetDirectoryName(installedPath)!);
        StopInstalledInstances(installedPath);
        CopyAtomically(sourcePath, installedPath);
        CopyLicense(sourcePath, installedPath);
        RegisterBackgroundService(installedPath);
    }

    public static string? PrepareInstalledCopy()
    {
        AppStorage.Ensure();
        var sourcePath = Path.GetFullPath(Application.ExecutablePath);
        var installedDirectory = Path.Combine(AppStorage.DirectoryPath, InstalledFolderName);
        Directory.CreateDirectory(installedDirectory);
        var installedPath = Path.Combine(installedDirectory, Path.GetFileName(sourcePath));

        if (!PathsEqual(sourcePath, installedPath))
        {
            var shouldCopy = !File.Exists(installedPath) || IsNewerVersion(sourcePath, installedPath);
            if (shouldCopy)
            {
                CopyAtomically(sourcePath, installedPath);
                CopyLicense(sourcePath, installedPath);
            }
            else if (!File.Exists(Path.Combine(installedDirectory, "LICENSE.txt")))
                CopyLicense(sourcePath, installedPath);
        }

        RegisterBackgroundService(installedPath);
        return PathsEqual(sourcePath, installedPath) ? null : installedPath;
    }

    public static void RegisterBackgroundService(string installedPath)
    {
        var installedDirectory = Path.GetDirectoryName(installedPath)!;
        Directory.CreateDirectory(installedDirectory);

        WriteServiceFiles(installedPath, installedDirectory);
        DesktopShortcutCreated = TryCreateShortcut(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            installedPath);
        TryCreateShortcut(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            installedPath);
        TrySetRunKey(installedPath, enabled: true);
    }

    public static void StartUninstallAndSelfDelete(string runningExecutablePath, bool deleteDataDirectory)
    {
        AppStorage.Ensure();
        var dataDirectory = AppStorage.DirectoryPath;
        var installedDirectory = Path.Combine(dataDirectory, InstalledFolderName);
        var legacyDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "EpsonAM5000Monitor");

        TrySetRunKey(runningExecutablePath, enabled: false);
        TryDeleteShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        TryDeleteShortcut(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
        TryDeleteFile(Path.Combine(installedDirectory, ServiceManifestName));
        TryDeleteFile(Path.Combine(installedDirectory, ServiceLauncherName));

        static string PsQuote(string path) => "'" + path.Replace("'", "''") + "'";
        var deleteDataFlag = deleteDataDirectory ? "$true" : "$false";
        var script =
            $"$waitId={Environment.ProcessId};" +
            $"$running={PsQuote(Path.GetFullPath(runningExecutablePath))};" +
            $"$appDir={PsQuote(Path.GetFullPath(installedDirectory))};" +
            $"$dataDir={PsQuote(Path.GetFullPath(dataDirectory))};" +
            $"$legacyDir={PsQuote(Path.GetFullPath(legacyDirectory))};" +
            $"$deleteData={deleteDataFlag};" +
            "try { $p=Get-Process -Id $waitId -ErrorAction SilentlyContinue; if($p){ $p.WaitForExit(10000) | Out-Null } } catch {};" +
            "foreach($proc in (Get-Process -Name 'EpsonAM5000Monitor' -ErrorAction SilentlyContinue)) { try { if($proc.Id -ne $waitId){ Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } } catch {} };" +
            "for($i=0; $i -lt 30; $i++){" +
            "  $ok=$true;" +
            "  try { if(Test-Path -LiteralPath $appDir){ Remove-Item -LiteralPath $appDir -Recurse -Force -ErrorAction Stop } } catch { $ok=$false };" +
            "  try { if(Test-Path -LiteralPath $running){ Remove-Item -LiteralPath $running -Force -ErrorAction Stop } } catch { $ok=$false };" +
            "  if($deleteData){" +
            "    try { if(Test-Path -LiteralPath $dataDir){ Remove-Item -LiteralPath $dataDir -Recurse -Force -ErrorAction Stop } } catch { $ok=$false };" +
            "    try { if(Test-Path -LiteralPath $legacyDir){ Remove-Item -LiteralPath $legacyDir -Recurse -Force -ErrorAction Stop } } catch { $ok=$false };" +
            "  }" +
            "  if($ok){ exit 0 }" +
            "  Start-Sleep -Milliseconds 400;" +
            "}";

        var encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -WindowStyle Hidden -EncodedCommand {encodedScript}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private static void WriteServiceFiles(string installedPath, string installedDirectory)
    {
        try
        {
            var version = FileVersionInfo.GetVersionInfo(installedPath).FileVersion ?? "";
            var manifest = new
            {
                ServiceName = RunValue,
                Product = "Epson Printer Monitor",
                Version = version,
                ExecutablePath = installedPath,
                Arguments = "--background",
                DataDirectory = AppStorage.DirectoryPath,
                UpdatedAtUtc = DateTime.UtcNow.ToString("O")
            };
            var manifestPath = Path.Combine(installedDirectory, ServiceManifestName);
            var manifestTemp = manifestPath + ".tmp";
            File.WriteAllText(manifestTemp, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            File.Move(manifestTemp, manifestPath, overwrite: true);

            var launcherPath = Path.Combine(installedDirectory, ServiceLauncherName);
            var launcherTemp = launcherPath + ".tmp";
            var launcherContent = $"@echo off\r\nstart \"\" /B \"{installedPath}\" --background\r\n";
            File.WriteAllText(launcherTemp, launcherContent, Encoding.ASCII);
            File.Move(launcherTemp, launcherPath, overwrite: true);
        }
        catch { }
    }

    private static void TrySetRunKey(string executablePath, bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (key is null) return;
            if (enabled) key.SetValue(RunValue, $"\"{executablePath}\" --background");
            else key.DeleteValue(RunValue, throwOnMissingValue: false);
        }
        catch { }
    }

    private static bool IsNewerVersion(string sourcePath, string installedPath)
    {
        var sourceVersion = FileVersionInfo.GetVersionInfo(sourcePath).FileVersion;
        var installedVersion = FileVersionInfo.GetVersionInfo(installedPath).FileVersion;
        if (!Version.TryParse(sourceVersion, out var source)
            || !Version.TryParse(installedVersion, out var installed))
            return Version.TryParse(sourceVersion, out _) && !Version.TryParse(installedVersion, out _);

        return source.CompareTo(installed) > 0;
    }

    private static void StopInstalledInstances(string installedPath)
    {
        try
        {
            using var stopSignal = EventWaitHandle.OpenExisting(StopEventName);
            stopSignal.Set();
        }
        catch { }

        var fullInstalledPath = Path.GetFullPath(installedPath);
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(installedPath)))
        {
            using (process)
            {
                string processPath;
                try { processPath = process.MainModule?.FileName ?? ""; }
                catch { continue; }
                if (!PathsEqual(processPath, fullInstalledPath) || process.Id == Environment.ProcessId) continue;

                try
                {
                    if (!process.WaitForExit(3000))
                        process.Kill(entireProcessTree: false);
                    if (!process.WaitForExit(5000))
                        throw new IOException(AppText.Pick(
                            "Ծրագրի նախորդ օրինակը չկանգնեց թարմացման համար։",
                            "The previous printer monitor instance did not stop for the update."));
                }
                catch (InvalidOperationException) { }
            }
        }
    }

    private static void CopyAtomically(string sourcePath, string destinationPath)
    {
        var temporaryPath = destinationPath + ".new";
        try
        {
            File.Copy(sourcePath, temporaryPath, overwrite: true);
            File.Move(temporaryPath, destinationPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
        }
    }

    private static void CopyLicense(string sourcePath, string installedPath)
    {
        var sourceLicense = Path.Combine(Path.GetDirectoryName(sourcePath)!, "LICENSE.txt");
        var installedLicense = Path.Combine(Path.GetDirectoryName(installedPath)!, "LICENSE.txt");
        if (!File.Exists(sourceLicense) || PathsEqual(sourceLicense, installedLicense)) return;
        CopyAtomically(sourceLicense, installedLicense);
    }

    private static bool TryCreateShortcut(string folder, string targetPath)
    {
        IShellLinkW? shortcut = null;
        try
        {
            if (string.IsNullOrWhiteSpace(folder)) return false;
            Directory.CreateDirectory(folder);

            var linkPath = Path.Combine(folder, ShortcutName);
            shortcut = (IShellLinkW)new ShellLink();
            shortcut.SetPath(targetPath);
            shortcut.SetDescription("Epson Printer Monitor");
            shortcut.SetWorkingDirectory(Path.GetDirectoryName(targetPath)!);
            shortcut.SetIconLocation(targetPath, 0);
            shortcut.SetShowCmd(1);
            ((IPersistFile)shortcut).Save(linkPath, true);
            return File.Exists(linkPath);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut))
                Marshal.FinalReleaseComObject(shortcut);
        }
    }

    private static void TryDeleteShortcut(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        TryDeleteFile(Path.Combine(folder, ShortcutName));
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int maxPath, IntPtr findData, uint flags);
        void GetIDList(out IntPtr itemIdList);
        void SetIDList(IntPtr itemIdList);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int maxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int maxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int maxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCommand);
        void SetShowCmd(int showCommand);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int maxPath, out int iconIndex);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string fileName, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string fileName);
        void GetCurFile(out IntPtr fileName);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }
}
