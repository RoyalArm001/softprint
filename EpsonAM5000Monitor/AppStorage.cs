using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;

namespace EpsonAM5000Monitor;

internal static class AppStorage
{
    private const string PreferredDirectoryPath = @"C:\Mota-Printer";
    private static readonly object Gate = new();
    private static string? _directoryPath;

    public static string DirectoryPath
    {
        get
        {
            Ensure();
            return _directoryPath!;
        }
    }

    public static void Ensure()
    {
        if (_directoryPath is not null) return;

        lock (Gate)
        {
            if (_directoryPath is not null) return;

            try
            {
                PreparePrivateDirectory(PreferredDirectoryPath);
                _directoryPath = PreferredDirectoryPath;
                MigrateLegacyFiles(_directoryPath);
            }
            catch
            {
                var fallback = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "EpsonAM5000Monitor");
                PreparePrivateDirectory(fallback);
                _directoryPath = fallback;
            }
        }
    }

    public static string ArchiveSentReport(string sourceFile, DateTime reportDate)
    {
        var yearDirectory = Path.Combine(DirectoryPath, "SentReports", reportDate.ToString("yyyy"));
        var monthDirectory = Path.Combine(yearDirectory, reportDate.ToString("MM"));
        PreparePrivateDirectory(monthDirectory);

        var destination = Path.Combine(monthDirectory, $"printer-report-{reportDate:yyyy-MM-dd}.csv");
        var temporary = destination + ".tmp";
        try
        {
            File.Copy(sourceFile, temporary, true);
            File.Move(temporary, destination, true);
            return destination;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    public static string ArchiveSentMonthlyReport(string sourceFile, DateTime reportMonth)
    {
        var month = new DateTime(reportMonth.Year, reportMonth.Month, 1);
        var yearDirectory = Path.Combine(DirectoryPath, "SentReports", month.ToString("yyyy"));
        var monthDirectory = Path.Combine(yearDirectory, month.ToString("MM"));
        PreparePrivateDirectory(monthDirectory);

        var destination = Path.Combine(monthDirectory, $"printer-monthly-report-{month:yyyy-MM}.csv");
        var temporary = destination + ".tmp";
        try
        {
            File.Copy(sourceFile, temporary, true);
            File.Move(temporary, destination, true);
            return destination;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private static void PreparePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);

        try
        {
            var currentUser = WindowsIdentity.GetCurrent().User
                ?? throw new UnauthorizedAccessException("The current Windows user could not be identified.");
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            const InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));

            new DirectoryInfo(path).SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
            // Folders copied from another PC or created by an administrator may deny WRITE_DAC.
            // Still use the directory when the current user can read and write files inside it.
        }
        catch (SecurityException)
        {
        }

        ProbeWriteAccess(path);
    }

    private static void ProbeWriteAccess(string path)
    {
        var probe = Path.Combine(path, $".write-check-{Guid.NewGuid():N}.tmp");
        using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        File.Delete(probe);
    }

    private static void MigrateLegacyFiles(string destinationDirectory)
    {
        var legacyDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "EpsonAM5000Monitor");
        if (string.Equals(Path.GetFullPath(legacyDirectory), Path.GetFullPath(destinationDirectory), StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(legacyDirectory)) return;

        foreach (var source in Directory.EnumerateFiles(legacyDirectory))
        {
            try
            {
                var destination = Path.Combine(destinationDirectory, Path.GetFileName(source));
                if (!File.Exists(destination)) File.Copy(source, destination);
            }
            catch { }
        }
    }
}
