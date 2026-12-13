using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace VolKnob;

/// <summary>
/// Self-update from GitHub Releases: checks the latest release, downloads VolKnob.exe,
/// verifies its size and SHA-256 (from GitHub's asset digest), swaps the running exe
/// (Windows allows renaming a running exe) and restarts.
/// </summary>
internal static class Updater
{
    public const string Repo = "unp1uggedd/VolKnob";
    public const string ReleasesUrl = $"https://github.com/{Repo}/releases/latest";
    public const string UpdatedArg = "--updated";
    private const string AssetName = "VolKnob.exe";

    public sealed record Release(Version Version, string Tag, string DownloadUrl, long Size, string? Sha256);

    public static Version CurrentVersion { get; } =
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);

    /// <summary>Only a single-file release build can replace itself (a dev build has VolKnob.dll next to it).</summary>
#pragma warning disable IL3000 // empty Location is exactly how we detect a single-file build
    public static bool CanSelfUpdate =>
        string.IsNullOrEmpty(typeof(Updater).Assembly.Location) && Environment.ProcessPath is not null;
#pragma warning restore IL3000

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VolKnob", CurrentVersion.ToString()));
        return http;
    }

    /// <returns>The latest release if it is newer than this build, otherwise null.</returns>
    public static async Task<Release?> CheckAsync()
    {
        using var http = CreateHttp();
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;
        version = new Version(version.Major, version.Minor, Math.Max(0, version.Build));
        if (version <= CurrentVersion) return null;

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (!string.Equals(asset.GetProperty("name").GetString(), AssetName, StringComparison.OrdinalIgnoreCase)) continue;
            string? digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
            string? sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? digest["sha256:".Length..].ToLowerInvariant()
                : null;
            return new Release(version, tag,
                asset.GetProperty("browser_download_url").GetString() ?? "",
                asset.GetProperty("size").GetInt64(), sha);
        }
        return null;
    }

    /// <summary>
    /// Downloads the release and puts it in place of the running exe.
    /// Returns the path of the new exe; the caller then starts it and exits.
    /// </summary>
    public static async Task<string> InstallAsync(Release release)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown exe path");
        string dir = Path.GetDirectoryName(exe)!;
        string downloaded = Path.Combine(dir, "VolKnob.exe.download");
        string old = Path.Combine(dir, "VolKnob.exe.old");

        using (var http = CreateHttp())
        using (var response = await http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead))
        {
            response.EnsureSuccessStatusCode();
            await using var file = File.Create(downloaded);
            await response.Content.CopyToAsync(file);
        }

        try
        {
            var info = new FileInfo(downloaded);
            if (info.Length != release.Size)
                throw new InvalidOperationException($"Size mismatch: {info.Length} != {release.Size}");
            if (release.Sha256 is not null)
            {
                await using var stream = File.OpenRead(downloaded);
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
                if (hash != release.Sha256) throw new InvalidOperationException("SHA-256 mismatch");
            }

            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);            // a running exe can be renamed, not overwritten
            try { File.Move(downloaded, exe); }
            catch
            {
                File.Move(old, exe);        // put the original back
                throw;
            }
            return exe;
        }
        finally
        {
            if (File.Exists(downloaded)) File.Delete(downloaded);
        }
    }

    public static void Restart(string exe, Version newVersion) =>
        Process.Start(new ProcessStartInfo(exe, $"{UpdatedArg} {newVersion}") { UseShellExecute = false });

    /// <summary>Removes the previous exe left behind by an update.</summary>
    public static void CleanupOld()
    {
        try
        {
            if (Environment.ProcessPath is { } exe)
            {
                string old = Path.Combine(Path.GetDirectoryName(exe)!, "VolKnob.exe.old");
                if (File.Exists(old)) File.Delete(old);
            }
        }
        catch (Exception ex) { Log.Write("Cleanup old exe: " + ex.Message); }
    }
}
