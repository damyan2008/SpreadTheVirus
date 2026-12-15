using System;
using System.IO;
using System.Threading;
using System.Windows;

namespace OnScreenGifs;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // Two copies would fight over the hotkeys and the layout file.
        using var instance = new Mutex(true, @"Local\OnScreenGifs.SingleInstance", out bool isFirst);

        // Started by an update: the old version is still quitting, so wait for it.
        bool afterUpdate = args.Length > 0 && args[0] == Updater.AfterUpdateArg;
        if (afterUpdate) args = args[1..];
        if (!isFirst && afterUpdate)
        {
            try { isFirst = instance.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { isFirst = true; } // it quit without releasing: ours now
        }

        if (!isFirst)
        {
            MessageBox.Show("OnScreenGifs is already running.", "OnScreenGifs", MessageBoxButton.OK, MessageBoxImage.Information);
            return 1;
        }

        // Optional first argument: path to the assets folder.
        string assetsDir = args.Length > 0 ? Path.GetFullPath(args[0]) : FindAssetsDir();
        Directory.CreateDirectory(assetsDir);

        // Closing the manager window quits everything.
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) =>
        {
            OverlayManager.Log($"ERROR: {e.Exception}");
            MessageBox.Show(e.Exception.Message, "OnScreenGifs error", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };

        var manager = new OverlayManager(assetsDir);
        app.Startup += (_, _) =>
        {
            // WPF makes the first window created the main window, so the manager window must
            // exist before any overlay does.
            var window = new ManagerWindow(manager);
            app.MainWindow = window;
            manager.Start();
            window.Show();
            if (afterUpdate) OverlayManager.Log($"Updated to v{Updater.ShortVersion(Updater.CurrentVersion)}");
            Updater.CleanUpInBackground();
        };
        app.Exit += (_, _) => manager.Stop();
        return app.Run();
    }

    // The assets folder sits next to the program. When run with `dotnet run` the program is in
    // bin\...\, so walk up to the project folder instead.
    static string FindAssetsDir()
    {
        // Not AppContext.BaseDirectory: the single-file exe unpacks itself to a temp folder,
        // and that is where BaseDirectory points.
        string exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        string nextToExe = Path.Combine(exeDir, "assets");
        if (Directory.Exists(nextToExe)) return nextToExe;

        for (var dir = new DirectoryInfo(exeDir); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "OnScreenGifs.csproj")))
                return Path.Combine(dir.FullName, "assets");

        return nextToExe;
    }
}
