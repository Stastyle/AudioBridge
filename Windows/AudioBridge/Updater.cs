using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AudioBridge;

/// <summary>
/// "Check for updates": asks GitHub for the latest release, downloads its AudioBridge.exe and
/// swaps it in place of the running file. Windows lets a running .exe be renamed (not
/// overwritten), so the old file becomes AudioBridge.exe.old and is deleted on the next start.
/// </summary>
internal static class Updater
{
    public const string ReleasesPage = "https://github.com/Stastyle/AudioBridge/releases/latest";
    private const string LatestApi = "https://api.github.com/repos/Stastyle/AudioBridge/releases/latest";
    private const string AssetName = "AudioBridge.exe";

    /// <summary>Command-line flag of a copy started by an update; it waits for the old copy to exit.</summary>
    public const string UpdatedFlag = "--updated";

    public sealed record Release(Version Version, string Tag, string? ExeUrl);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("AudioBridge-Updater");
        return c;
    }

    public static Version Current
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return Normalize(v);
        }
    }

    public static string Display(Version v) => $"{v.Major}.{v.Minor}.{v.Build}";

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    public static async Task<Release> GetLatestAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, LatestApi);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;

        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version))
            throw new InvalidDataException($"The latest release has an unexpected tag \"{tag}\".");

        string? url = null;
        if (root.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                if (string.Equals(a.GetProperty("name").GetString(), AssetName, StringComparison.OrdinalIgnoreCase))
                {
                    url = a.GetProperty("browser_download_url").GetString();
                    break;
                }
            }
        }
        return new Release(Normalize(version), tag, url);
    }

    /// <summary>
    /// Downloads the new exe next to the running one and swaps the files. Returns the path to start.
    /// Throws if the folder isn't writable (for example under Program Files without admin rights).
    /// </summary>
    public static async Task<string> DownloadAndReplaceAsync(Release release, CancellationToken ct = default)
    {
        if (release.ExeUrl == null) throw new InvalidOperationException($"Release {release.Tag} has no {AssetName}.");
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't tell where AudioBridge.exe is.");
        string dir = Path.GetDirectoryName(exe)!;
        string tmp = Path.Combine(dir, Path.GetFileName(exe) + ".download");
        string old = exe + ".old";

        try
        {
            using (var resp = await Http.GetAsync(release.ExeUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None);
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }

            // A truncated download must never replace a working app.
            if (new FileInfo(tmp).Length < 1_000_000)
                throw new InvalidDataException("The downloaded file is too small to be AudioBridge.exe.");

            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try
            {
                File.Move(tmp, exe);
            }
            catch
            {
                File.Move(old, exe); // put the running version back
                throw;
            }
            return exe;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
        }
    }

    /// <summary>Starts the updated copy; it waits until this one has exited (see Program.Main).</summary>
    public static void StartUpdated(string exe) =>
        Process.Start(new ProcessStartInfo(exe, UpdatedFlag) { UseShellExecute = false });

    /// <summary>Removes the previous version left behind by an update.</summary>
    public static void CleanUpOldVersion()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe != null && File.Exists(exe + ".old")) File.Delete(exe + ".old");
        }
        catch { /* the old copy may still be closing; next start tries again */ }
    }
}
