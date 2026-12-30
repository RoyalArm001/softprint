namespace EpsonAM5000Monitor;

using System.Diagnostics;

internal static class Program
{
    private const string MutexName = @"Local\EpsonAM5000Monitor_SingleInstance";
    private const string UpdateMutexName = @"Local\EpsonAM5000Monitor_Update";
    private const string ShowEventName = @"Local\EpsonAM5000Monitor_ShowWindow";

    [STAThread]
    private static void Main(string[] args)
    {
        var startHidden = args.Any(arg => arg.Equals("--background", StringComparison.OrdinalIgnoreCase));
        ApplicationConfiguration.Initialize();
        SetSavedLanguage();

        if (TryUpdateInstalledCopy(args, startHidden)) return;

        using var singleInstance = new Mutex(false, MutexName);
        var hasHandle = false;
        try
        {
            hasHandle = singleInstance.WaitOne(TimeSpan.FromSeconds(3), false);
        }
        catch (AbandonedMutexException)
        {
            hasHandle = true;
        }

        if (!hasHandle)
        {
            if (!startHidden) SignalExistingInstanceOrLaunchInstalled(args);
            return;
        }

        try
        {
            using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            using var stopEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AppInstaller.StopEventName);

            try
            {
                var installedPath = AppInstaller.PrepareInstalledCopy();
                if (installedPath is not null)
                {
                    StartApplication(installedPath, args);
                    return;
                }
            }
            catch (Exception ex)
            {
                if (!startHidden)
                    MessageBox.Show(
                        AppText.Pick(
                            $"Տեղադրված պատճենը պատրաստել չհաջողվեց։ Ծրագիրը կաշխատի ընթացիկ տեղից։\n{ex.Message}",
                            $"The installed copy could not be prepared. The app will run from its current location.\n{ex.Message}"),
                        AppText.Pick("Epson տպիչների մոնիտոր", "Epson Printer Monitor"),
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            Application.Run(new MainForm(startHidden, showEvent, stopEvent));
        }
        finally
        {
            try { singleInstance.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
    }

    private static bool TryUpdateInstalledCopy(string[] args, bool startHidden)
    {
        string sourcePath;
        string installedPath;
        try
        {
            sourcePath = Path.GetFullPath(Application.ExecutablePath);
            installedPath = AppInstaller.GetInstalledExecutablePath();
            if (!AppInstaller.IsUpdateAvailable(sourcePath, installedPath)) return false;
        }
        catch (Exception ex)
        {
            if (!startHidden)
                MessageBox.Show(
                    AppText.Pick(
                        $"Չհաջողվեց ստուգել տեղադրված տարբերակի թարմացումը։\n{ex.Message}",
                        $"Could not check for an installed update.\n{ex.Message}"),
                    AppText.Pick("Epson տպիչների մոնիտոր", "Epson Printer Monitor"),
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        using var updateMutex = new Mutex(false, UpdateMutexName);
        var ownsUpdateMutex = false;
        try
        {
            ownsUpdateMutex = updateMutex.WaitOne(0, false);
        }
        catch (AbandonedMutexException)
        {
            ownsUpdateMutex = true;
        }

        if (!ownsUpdateMutex)
        {
            if (!startHidden) SignalExistingInstanceOrLaunchInstalled(args);
            return true;
        }

        try
        {
            var currentVersion = FileVersionInfo.GetVersionInfo(installedPath).FileVersion;
            var newVersion = FileVersionInfo.GetVersionInfo(sourcePath).FileVersion;
            if (!startHidden)
            {
                var prompt = AppText.Pick(
                    $"Հայտնաբերվել է ծրագրի նոր տարբերակը՝ {newVersion}։ Թարմացնե՞լ տեղադրված {currentVersion} տարբերակը։ Ընթացիկ ծրագիրը կփակվի և կվերագործարկվի թարմացումից հետո։",
                    $"A newer printer monitor version ({newVersion}) is available. Update the installed version ({currentVersion}) now? The current app will close and restart after the update.");
                var answer = MessageBox.Show(prompt, AppText.Pick("Ծրագրի թարմացում", "Printer Monitor Update"),
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1);
                if (answer != DialogResult.Yes)
                {
                    SignalExistingInstanceOrLaunchInstalled(args);
                    return true;
                }
            }

            AppInstaller.InstallUpdateFromSource(sourcePath, installedPath);
            StartApplication(installedPath, args);
            return true;
        }
        catch (Exception ex)
        {
            if (!startHidden)
                MessageBox.Show(
                    AppText.Pick(
                        $"Թարմացումը տեղադրել չհաջողվեց։\n{ex.Message}",
                        $"The update could not be installed.\n{ex.Message}"),
                    AppText.Pick("Ծրագրի թարմացում", "Printer Monitor Update"),
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        finally
        {
            try { updateMutex.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
    }

    private static void SignalExistingInstanceOrLaunchInstalled(string[] args)
    {
        try
        {
            using var showSignal = EventWaitHandle.OpenExisting(ShowEventName);
            showSignal.Set();
            return;
        }
        catch { }

        var installedPath = AppInstaller.GetInstalledExecutablePath();
        if (File.Exists(installedPath)) StartApplication(installedPath, args);
    }

    private static void SetSavedLanguage()
    {
        try
        {
            var preferencesPath = Path.Combine(AppStorage.DirectoryPath, "preferences.json");
            if (!File.Exists(preferencesPath)) return;
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(preferencesPath));
            if (document.RootElement.TryGetProperty("Language", out var language))
                AppText.SetLanguage(language.GetString());
        }
        catch { }
    }

    private static void StartApplication(string executablePath, IEnumerable<string> args)
    {
        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executablePath)!
        };
        foreach (var argument in args) startInfo.ArgumentList.Add(argument);
        Process.Start(startInfo);
    }
}
