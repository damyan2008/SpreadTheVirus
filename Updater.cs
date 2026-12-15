using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace OnScreenGifs;

// Updates the published exe from the GitHub releases, and cleans up after earlier versions.
//
// Releases are tagged "v<version>" (v1.4) and carry the exe as an asset named OnScreenGifs.exe.
// The <Version> in OnScreenGifs.csproj must match the tag of the release the exe is published for.
//
// A running exe can't be overwritten, but it can be renamed: the update downloads the new exe next
// to the old one, renames the old one to <name>.old, moves the new one into its place and starts it.
// The new instance deletes the .old file when it starts.
static class Updater
{
    const string LatestReleaseUrl = "https://api.github.com/repos/damyan2008/SpreadTheVirus/releases/latest";
    const string AssetName = "OnScreenGifs.exe";
    public const string AfterUpdateArg = "--after-update";

    public record Release(Version Version, string Tag, string DownloadUrl, long Size);

    static readonly Lazy<HttpClient> http = new(() =>
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("OnScreenGifs-updater");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    });

    // The version this exe was built as (from <Version> in the csproj).
    public static Version CurrentVersion => Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0));

    public static string ShortVersion(Version v) =>
        v.Revision > 0 ? v.ToString(4) : v.Build > 0 ? v.ToString(3) : v.ToString(2);

    // The running program's exe.
    static string? ExePath => Environment.ProcessPath;

    // True only for the published single-file exe. It unpacks itself to a temp folder, so its
    // BaseDirectory differs from the exe's folder; under `dotnet run` the two are the same.
    public static bool IsPublishedExe
    {
        get
        {
            string? exe = ExePath;
            if (exe == null) return false;
            string exeDir = Path.GetFullPath(Path.GetDirectoryName(exe)!).TrimEnd('\\');
            string baseDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
            return !exeDir.Equals(baseDir, StringComparison.OrdinalIgnoreCase);
        }
    }

    // --- Check ---------------------------------------------------------------

    // The latest release, or null if it has no exe or its tag isn't a version.
    public static async Task<Release?> GetLatestAsync()
    {
        using var response = await http.Value.GetAsync(LatestReleaseUrl);
        if ((int)response.StatusCode == 404) return null; // no releases yet
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!TryParseTag(tag, out Version version)) return null;

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (!string.Equals(asset.GetProperty("name").GetString(), AssetName, StringComparison.OrdinalIgnoreCase)) continue;
            string? url = asset.GetProperty("browser_download_url").GetString();
            if (url == null) continue;
            return new Release(version, tag, url, asset.GetProperty("size").GetInt64());
        }
        return null;
    }

    static bool TryParseTag(string tag, out Version version)
    {
        string s = tag.Trim().TrimStart('v', 'V');
        if (!s.Contains('.')) s += ".0"; // "v1" -> 1.0
        bool ok = Version.TryParse(s, out Version? parsed);
        version = ok ? Normalize(parsed!) : new Version(0, 0);
        return ok;
    }

    // 1.4 and 1.4.0.0 must compare equal.
    static Version Normalize(Version v) =>
        new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    // --- Download and restart ------------------------------------------------

    // Downloads the release over the running exe and starts it. The caller then quits this instance.
    public static async Task DownloadAndStartAsync(Release release, IProgress<int> percent)
    {
        string exe = ExePath ?? throw new InvalidOperationException("Can't find the program's exe.");
        string newPath = exe + ".new";
        string oldPath = exe + ".old";

        try
        {
            using (var response = await http.Value.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? release.Size;
                await using var source = await response.Content.ReadAsStreamAsync();
                await using var target = new FileStream(newPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                long done = 0;
                int lastPercent = -1;
                int read;
                while ((read = await source.ReadAsync(buffer)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read));
                    done += read;
                    int p = total > 0 ? (int)(done * 100 / total) : 0;
                    if (p != lastPercent) { lastPercent = p; percent.Report(p); }
                }
            }

            // Make sure it's a whole Windows program before touching the old one.
            var info = new FileInfo(newPath);
            if (release.Size > 0 && info.Length != release.Size)
                throw new IOException($"The download is incomplete ({info.Length:N0} of {release.Size:N0} bytes).");
            using (var check = File.OpenRead(newPath))
                if (check.ReadByte() != 'M' || check.ReadByte() != 'Z')
                    throw new IOException("The downloaded file isn't a Windows program.");
        }
        catch
        {
            TryDelete(newPath);
            throw;
        }

        // Swap: running exe -> .old, download -> exe. Put the old one back if the second step fails.
        TryDelete(oldPath);
        File.Move(exe, oldPath);
        try
        {
            File.Move(newPath, exe);
        }
        catch
        {
            File.Move(oldPath, exe);
            TryDelete(newPath);
            throw;
        }

        // Start the new version with the same arguments. It waits for this instance to quit.
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        start.ArgumentList.Add(AfterUpdateArg);
        foreach (string arg in Environment.GetCommandLineArgs().Skip(1))
            if (arg != AfterUpdateArg) start.ArgumentList.Add(arg);
        Process.Start(start);
    }

    // --- Cleanup -------------------------------------------------------------

    // Deletes the exe left behind by an update, and the temp folders older builds unpacked
    // themselves to. Runs in the background; a few seconds late so a just-quit old version is gone.
    public static void CleanUpInBackground()
    {
        if (!IsPublishedExe) return;
        Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            try
            {
                if (ExePath != null) DeleteOldExe(ExePath + ".old");
                DeleteOldUnpackedCopies();
            }
            catch (Exception ex)
            {
                LogOnUi($"Cleanup failed: {ex.Message}");
            }
        });
    }

    static void DeleteOldExe(string oldPath)
    {
        for (int attempt = 0; attempt < 10 && File.Exists(oldPath); attempt++)
        {
            try { File.Delete(oldPath); }
            catch (IOException) { Thread.Sleep(1000); }
            catch (UnauthorizedAccessException) { Thread.Sleep(1000); }
        }
        if (File.Exists(oldPath)) LogOnUi($"Couldn't delete the old version: {oldPath}");
    }

    // The exe unpacks to %TEMP%\.net\<exe name>\<build hash>\; every build gets a new folder.
    // Deletes all sibling folders of the running one. A folder is first renamed, which fails while
    // any of its files are open, so a copy that is still running is left alone.
    static void DeleteOldUnpackedCopies()
    {
        var current = new DirectoryInfo(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\'));
        var parent = current.Parent;
        // Only touch the layout the .NET host makes, so a custom extract folder is never emptied.
        if (parent?.Parent == null || !parent.Parent.Name.Equals(".net", StringComparison.OrdinalIgnoreCase)) return;
        string exeName = Path.GetFileNameWithoutExtension(ExePath ?? "");
        if (!parent.Name.Equals(exeName, StringComparison.OrdinalIgnoreCase)) return;

        int deleted = 0;
        long freed = 0;
        foreach (var dir in parent.GetDirectories())
        {
            if (dir.FullName.Equals(current.FullName, StringComparison.OrdinalIgnoreCase)) continue;
            string doomed = dir.Name.EndsWith(".delete", StringComparison.OrdinalIgnoreCase) ? dir.FullName : dir.FullName + ".delete";
            try
            {
                if (doomed != dir.FullName) Directory.Move(dir.FullName, doomed);
            }
            catch (IOException) { continue; }               // in use by another running copy
            catch (UnauthorizedAccessException) { continue; }
            long size = 0;
            try { size = new DirectoryInfo(doomed).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }
            try
            {
                Directory.Delete(doomed, recursive: true);
                deleted++;
                freed += size;
            }
            catch (Exception) { } // leftovers keep the .delete name and are retried next start
        }
        if (deleted > 0) LogOnUi($"Deleted {deleted} old unpacked cop{(deleted == 1 ? "y" : "ies")} ({freed / (1024 * 1024):N0} MB) from {parent.FullName}");
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    // The log isn't thread-safe; write it from the UI thread.
    static void LogOnUi(string message) =>
        Application.Current?.Dispatcher.BeginInvoke(() => OverlayManager.Log(message));
}
