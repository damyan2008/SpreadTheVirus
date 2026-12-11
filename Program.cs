using System;
using System.IO;
using System.Windows;

namespace OnScreenGifs;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // Optional first argument: path to the assets folder.
        string assetsDir = args.Length > 0 ? Path.GetFullPath(args[0]) : FindAssetsDir();
        Directory.CreateDirectory(assetsDir);

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var manager = new OverlayManager(assetsDir);
        app.Startup += (_, _) => manager.Start();
        app.Exit += (_, _) => manager.Stop();
        return app.Run();
    }

    // Looks for "assets" in the current directory, then walks up from the build output
    // folder (bin\Debug\...) so `dotnet run` finds the project's assets folder.
    static string FindAssetsDir()
    {
        string cwdAssets = Path.Combine(Directory.GetCurrentDirectory(), "assets");
        if (Directory.Exists(cwdAssets)) return cwdAssets;

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "assets");
            if (Directory.Exists(candidate)) return candidate;
            if (File.Exists(Path.Combine(dir.FullName, "OnScreenGifs.csproj"))) return candidate;
        }
        return cwdAssets;
    }
}
