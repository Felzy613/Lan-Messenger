using LanMessenger.Core.Persistence;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace LanMessenger.Core.Services;

// Represents an available update found on GitHub Releases.
// Sha256Url is null when the feed did not list the sidecar.
public sealed record UpdateInfo(string Version, string Notes, Uri DownloadUrl, Uri? Sha256Url, long ExpectedSize);

/// <summary>
/// What a check found. With neither set this version is the newest. An Error
/// means the question was not answered, which is not the same thing.
/// </summary>
public sealed record UpdateCheck(UpdateInfo? Available = null, string? Error = null);

/// <summary>An update that was stopped, in words for the user.</summary>
public sealed class UpdateException(string message) : Exception(message);

public enum UpdateProgressState { Idle, Downloading, Verifying, Installing, Failed }

public sealed record UpdateProgress(UpdateProgressState State, double Fraction = 0, string? Message = null);

// Fetches updates from GitHub Releases, picks the Windows installer asset,
// downloads it and verifies its SHA256, then spawns the Inno Setup installer in
// silent mode and exits.
//
// Until the installer is known to be running this version stays open and shows
// what went wrong. After that a small hidden script waits for the installer and
// reopens the app if it is not running by then, and that launch reports an
// update that did not take (FinishPreviousUpdate).
//
// Release layout (matching .github/workflows/release.yml):
//   - Combined tag:      release-winX.Y.Z-macA.B.C   ← preferred
//   - Per-platform tag:  windows-vX.Y.Z               ← fallback
//   - Asset:             LanMessenger-Setup-X.Y.Z.exe
//   - Sidecar:           LanMessenger-Setup-X.Y.Z.exe.sha256  (required;
//                        always on the per-platform release)
public sealed class UpdateService
{
    public static UpdateService Shared { get; } = new();

    private static readonly HttpClient _http = CreateClient();
    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("LanMessenger-Windows", CurrentStaticVersion));
        c.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        c.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return c;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);

    private UpdateService() { }

    public string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    private static string CurrentStaticVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    // MARK: - Check

    public async Task<UpdateCheck> CheckAsync(string repo, CancellationToken ct = default)
    {
        repo = repo?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(repo)) { Log("CheckAsync: empty repo"); return new(Error: "no update repo is set"); }

        // per_page=100 rather than GitHub's default 30: every version ships as
        // up to three releases (macos-v, windows-v, combined), so 30 is only
        // ~10 versions of history — not enough to merge the changelog for
        // someone a long way behind.
        var url = $"https://api.github.com/repos/{repo}/releases?per_page=100";
        Log($"Checking {url}");
        try
        {
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log($"HTTP {(int)resp.StatusCode} from GitHub");
                return new(Error: $"GitHub returned status {(int)resp.StatusCode}");
            }
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) { Log("Unexpected JSON shape"); return new(Error: "the release feed could not be read"); }

            var picked = PickLatestWindows(doc.RootElement);
            if (picked is null) { Log("No Windows release found"); return new(Error: "no Windows version was found in the release feed"); }

            if (CompareVersions(picked.Version, CurrentVersion) > 0)
            {
                Log($"Update available: {picked.Version} (we're on {CurrentVersion})");
                return new(Available: picked);
            }
            Log($"Already on latest ({CurrentVersion} >= {picked.Version})");
            return new();
        }
        catch (Exception ex) { Log($"Check failed: {ex.Message}"); return new(Error: ex.Message); }
    }

    // MARK: - Download + verify + install

    public async Task<bool> DownloadAndInstallAsync(
        UpdateInfo info,
        Action<UpdateProgress>? onProgress = null,
        CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            Log("Refusing concurrent install");
            onProgress?.Invoke(new(UpdateProgressState.Failed, 0, "Update already running"));
            return false;
        }
        try
        {
            var stagingDir = ConfigStore.Shared.UpdateStagingDirectory;
            Directory.CreateDirectory(stagingDir);

            // Single-process install lock.
            var lockPath = Path.Combine(stagingDir, "install.lock");
            FileStream? lockFile = null;
            try { lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch
            {
                Log("Install lock held by another process");
                onProgress?.Invoke(new(UpdateProgressState.Failed, 0, "Another instance is updating"));
                return false;
            }

            try
            {
                var fileName = Path.GetFileName(info.DownloadUrl.AbsolutePath);
                if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    fileName = $"LanMessenger-Setup-{info.Version}.exe";
                var setupPath = Path.Combine(stagingDir, fileName);
                // Installers of earlier updates, and this one's if it was tried before.
                foreach (var old in Directory.GetFiles(stagingDir).Where(f => f != lockPath))
                    try { File.Delete(old); } catch (Exception ex) { Log($"Could not remove {old}: {ex.Message}"); }
                RequireDiskSpace();

                // Step 1: the checksum, before anything large is downloaded for nothing.
                onProgress?.Invoke(new(UpdateProgressState.Downloading, 0));
                var expectedSHA256 = await ExpectedSha256Async(SidecarCandidates(info), FetchTextAsync, ct: ct).ConfigureAwait(false);
                Log($"Expected SHA256: {expectedSHA256}");

                // Step 2: download
                Log($"Downloading {info.DownloadUrl} → {setupPath}");
                await DownloadAsync(info.DownloadUrl, setupPath, info.ExpectedSize, p =>
                    onProgress?.Invoke(new(UpdateProgressState.Downloading, p * 0.9)), ct).ConfigureAwait(false);
                Log($"Download complete ({new FileInfo(setupPath).Length} bytes)");

                // Step 3: verify SHA256
                onProgress?.Invoke(new(UpdateProgressState.Verifying, 0.9));
                var actualSHA256 = await ComputeSHA256HexAsync(setupPath, ct).ConfigureAwait(false);
                Log($"Actual SHA256:   {actualSHA256}");
                if (!string.Equals(actualSHA256, expectedSHA256, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("Integrity check failed — download may be corrupt");
                Log("SHA256 verified ✓");

                // Step 4: launch installer
                onProgress?.Invoke(new(UpdateProgressState.Installing, 1));
                Log("Launching installer in silent mode");

                // Kill all other instances of this app so the installer isn't blocked
                // waiting for files to be unlocked.
                var currentPid = Environment.ProcessId;
                foreach (var proc in Process.GetProcessesByName("LanMessenger"))
                {
                    if (proc.Id == currentPid) continue;
                    try { proc.Kill(entireProcessTree: true); proc.WaitForExit(2000); } catch { }
                }

                // Remove Zone.Identifier so ShellExecute elevation proceeds cleanly.
                try { File.Delete(setupPath + ":Zone.Identifier"); } catch { }

                // Both before anything can close this copy: the installer may do that itself.
                var pendingPath = Path.Combine(stagingDir, PendingFileName);
                File.WriteAllText(pendingPath, JsonSerializer.Serialize(
                    new PendingUpdate(CurrentVersion, info.Version, Path.GetFileNameWithoutExtension(setupPath))));
                try
                {
                    using var installer = StartInstaller(setupPath);
                    if (installer is not null)
                    {
                        StartRelauncher(stagingDir, installer.Id);
                        if (StoppedEarly(installer) is { } code)
                            throw new UpdateException($"The installer stopped with code {code}. Nothing was changed.");
                    }
                }
                catch
                {
                    try { File.Delete(pendingPath); } catch { }
                    throw;
                }

                Log("Installer spawned — force-exiting so the installer can replace files");
                _ = Task.Run(() =>
                {
                    // Environment.Exit is synchronous and kills the process immediately,
                    // unlike Application.Current.Exit() which queues an async WinUI shutdown
                    // and can leave file handles open long enough to block the installer.
                    Environment.Exit(0);
                });
                return true;
            }
            finally { lockFile?.Dispose(); try { File.Delete(lockPath); } catch { } }
        }
        catch (Exception ex)
        {
            Log($"Install failed: {ex}");
            onProgress?.Invoke(new(UpdateProgressState.Failed, 0, ex.Message));
            return false;
        }
        finally { _gate.Release(); }
    }

    // MARK: - Around the installer

    /// <summary>
    /// Starts the installer elevated. Throws whenever it did not start, so that
    /// this version stays open; null means it runs but cannot be watched.
    /// </summary>
    private static Process? StartInstaller(string setupPath)
    {
        try
        {
            return Process.Start(new ProcessStartInfo(setupPath)
            {
                Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Log("UAC prompt declined by user");
            throw new UpdateException("Update canceled");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // Error 5 (access denied) used to be taken for "it will start after
            // the prompt", and the app closed itself for an installer that was
            // never coming. Only an installer that is there counts.
            Log($"ShellExecute failed with error {ex.NativeErrorCode}: {ex.Message}");
            Thread.Sleep(1000);
            return Process.GetProcessesByName(Path.GetFileNameWithoutExtension(setupPath)).FirstOrDefault()
                ?? throw new UpdateException($"Windows did not start the installer: {ex.Message}");
        }
    }

    // Installing takes longer than two seconds, so an installer that is gone by
    // then with an error gave up before it touched anything.
    private static int? StoppedEarly(Process installer)
    {
        try { return installer.WaitForExit(2000) && installer.ExitCode != 0 ? installer.ExitCode : null; }
        catch (Exception ex) { Log($"Could not watch the installer: {ex.Message}"); return null; }
    }

    // The installer replaces the app file by file, so running out of space half
    // way would leave neither version.
    private static void RequireDiskSpace()
    {
        long needed, free;
        try
        {
            needed = new DirectoryInfo(AppContext.BaseDirectory)
                .EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            free = new DriveInfo(Path.GetPathRoot(AppContext.BaseDirectory)!).AvailableFreeSpace;
        }
        catch (Exception ex) { Log($"Could not check disk space: {ex.Message}"); return; }
        if (free < needed)
            throw new UpdateException($"Not enough disk space: {needed / 1_000_000} MB is needed, {free / 1_000_000} MB is free");
    }

    /// <summary>
    /// Waits for the installer to finish, then opens the app if nothing else
    /// did. The installer opens the new version itself; this is for when it
    /// fails, which used to leave the user with no app running and no reason.
    /// </summary>
    public const string RelaunchScript = """
        param([int]$InstallerPid, [string]$App, [int]$Grace = 5)
        $ErrorActionPreference = 'SilentlyContinue'
        for ($i = 0; $i -lt 900 -and (Get-Process -Id $InstallerPid); $i++) { Start-Sleep -Seconds 1 }
        Start-Sleep -Seconds $Grace
        $name = [IO.Path]::GetFileNameWithoutExtension($App)
        if (-not (Get-Process -Name $name)) { Start-Process -FilePath $App }
        """;

    private static void StartRelauncher(string stagingDir, int installerPid)
    {
        try
        {
            var script = Path.Combine(stagingDir, "relaunch.ps1");
            File.WriteAllText(script, RelaunchScript);
            RelauncherProcess(script, installerPid, Environment.ProcessPath!)?.Dispose();
        }
        catch (Exception ex) { Log($"Could not start the relauncher: {ex.Message}"); }
    }

    public static Process? RelauncherProcess(string script, int installerPid, string app, int grace = 5)
    {
        var psi = new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute  = false,
            CreateNoWindow   = true,
            // Not the app's own folder, which the installer has to replace.
            WorkingDirectory = Path.GetTempPath(),
        };
        foreach (var argument in new[]
                 {
                     "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                     "-InstallerPid", installerPid.ToString(), "-App", app, "-Grace", grace.ToString(),
                 })
            psi.ArgumentList.Add(argument);
        return Process.Start(psi);
    }

    public sealed record PendingUpdate(string From, string To, string Installer);
    public const string PendingFileName = "pending.json";

    /// <summary>
    /// What to tell the user about the update this launch follows: null when
    /// there was none or it worked.
    /// </summary>
    public string? FinishPreviousUpdate() => FinishPreviousUpdate(
        ConfigStore.Shared.UpdateStagingDirectory, CurrentVersion,
        name => Process.GetProcessesByName(name).Length > 0);

    public static string? FinishPreviousUpdate(string stagingDir, string running, Func<string, bool> isRunning)
    {
        var path = Path.Combine(stagingDir, PendingFileName);
        if (!File.Exists(path)) return null;
        try
        {
            var pending = JsonSerializer.Deserialize<PendingUpdate>(File.ReadAllText(path));
            var updated = pending is null || CompareVersions(running, pending.To) >= 0;
            // Opened by hand while the installer is still at work: too early to say.
            if (!updated && isRunning(pending!.Installer)) return null;

            foreach (var file in Directory.GetFiles(stagingDir))
                try { File.Delete(file); } catch { }   // the installer may still be closing; the next update removes it
            if (updated)
            {
                Log($"Updated {pending?.From} → {pending?.To}");
                return null;
            }
            var message = $"The update to version {pending!.To} was not installed. You still have version {running}.";
            Log(message);
            return message;
        }
        catch (Exception ex) { Log($"Could not read {path}: {ex.Message}"); return null; }
    }

    // MARK: - Checksum

    /// <summary>
    /// Where the sidecar for <paramref name="info"/> can be. A combined release
    /// carries only the installers, so after the one the feed listed comes the
    /// address it always has on the per-platform release.
    /// </summary>
    public static List<Uri> SidecarCandidates(UpdateInfo info)
    {
        var asset = info.DownloadUrl.Segments[^1];
        var perPlatform = new Uri(info.DownloadUrl, $"../windows-v{info.Version}/{asset}.sha256");
        return new[] { info.Sha256Url, perPlatform }.OfType<Uri>().Distinct().ToList();
    }

    /// <summary>
    /// The hex SHA256 the download has to match. Throws rather than returning
    /// nothing: installing with only a size check is what this replaced.
    /// </summary>
    public static async Task<string> ExpectedSha256Async(
        IEnumerable<Uri> candidates,
        Func<Uri, CancellationToken, Task<(int Status, string Text)>> fetch,
        int[]? retryDelays = null,
        CancellationToken ct = default)
    {
        string? problem = null;
        foreach (var url in candidates)
        {
            foreach (var delay in new[] { 0 }.Concat(retryDelays ?? [1000, 3000]))
            {
                if (delay > 0) await Task.Delay(delay, ct).ConfigureAwait(false);
                try
                {
                    var (status, text) = await fetch(url, ct).ConfigureAwait(false);
                    if (status == 200)
                    {
                        if (ParseSidecar(text) is { } hex) return hex;
                        problem = "it is not a checksum file";
                        break;
                    }
                    if (status == 404) break;
                    problem = $"HTTP {status}";
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { problem = ex.Message; }
            }
        }
        throw new UpdateException(problem is null
            ? "Not installed: no checksum was published for this version, so the download can't be checked."
            : $"Not installed: the checksum for this version could not be downloaded ({problem}). Try again later.");
    }

    /// <summary>"&lt;hex&gt;  &lt;filename&gt;" (sha256sum format) or just "&lt;hex&gt;".</summary>
    public static string? ParseSidecar(string text) =>
        text.Split([' ', '\t', '\r', '\n', '\uFEFF', '*'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(p => p.Length == 64 && p.All(char.IsAsciiHexDigit))?.ToLowerInvariant();

    private static async Task<(int Status, string Text)> FetchTextAsync(Uri url, CancellationToken ct)
    {
        Log($"Fetching SHA256 sidecar: {url}");
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    // MARK: - Release notes

    /// Strips the parts of a GitHub release body that belong on the release
    /// page rather than in an in-app changelog: everything from the first
    /// "---" rule or a "## Downloads" / "## Install" heading, plus a leading
    /// "## What's New" heading (combined releases carry one, per-platform
    /// pre-releases do not, and the panel already names the version).
    public static string StripReleasePageSections(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var lines  = raw.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        var result = new List<string>();
        foreach (var line in lines)
        {
            var t = line.Trim();
            if (t == "---" || t.StartsWith("## Downloads", StringComparison.Ordinal)
                           || t.StartsWith("## Install", StringComparison.Ordinal))
                break;
            if (result.Count == 0)
            {
                if (t.Length == 0) continue;
                if (t.StartsWith("## What's New", StringComparison.OrdinalIgnoreCase)) continue;
            }
            result.Add(line);
        }
        while (result.Count > 0 && string.IsNullOrWhiteSpace(result[^1]))
            result.RemoveAt(result.Count - 1);
        return string.Join("\n", result);
    }

    /// Changelog for an update, covering *every* release between the running
    /// version and the one being offered — newest first, each under its own
    /// "## Version X.Y.Z" heading.
    ///
    /// Skipping releases is the ordinary case: anyone who has not opened the
    /// app for a week is several versions behind. Showing only the newest
    /// release's body hid every change made in between, so "what am I about to
    /// install" was only ever answered for the last hop.
    ///
    /// The input may list the same version twice — a per-platform pre-release
    /// and the combined release carry the same build — so versions are
    /// de-duplicated and the caller's ordering decides which body wins. A
    /// release whose body is empty after stripping loses to the duplicate that
    /// still has content.
    public static string MergedReleaseNotes(
        IEnumerable<(string Version, string Body)> releases,
        string currentVersion,
        string targetVersion)
    {
        // Stable version-descending order; the original index is the tiebreak
        // so callers keep control over which duplicate wins.
        var candidates = releases
            .Select((r, i) => (r.Version, r.Body, Index: i))
            .Where(r => !string.IsNullOrEmpty(r.Version)
                        && CompareVersions(r.Version, currentVersion) > 0
                        && CompareVersions(r.Version, targetVersion) <= 0)
            .OrderBy(r => r, Comparer<(string Version, string Body, int Index)>.Create(
                (a, b) =>
                {
                    var cmp = CompareVersions(b.Version, a.Version); // newest first
                    return cmp != 0 ? cmp : a.Index - b.Index;       // then input order
                }))
            .ToList();

        var sections = new List<(string Version, string Body)>();
        var seen     = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (seen.Contains(candidate.Version)) continue;
            var body = StripReleasePageSections(candidate.Body);
            if (string.IsNullOrWhiteSpace(body)) continue;
            seen.Add(candidate.Version);
            sections.Add((candidate.Version, body));
        }

        // One hop reads better without a heading repeating what the panel
        // already says; two or more need to be told apart.
        if (sections.Count == 0) return "";
        if (sections.Count == 1) return sections[0].Body;
        return string.Join("\n\n",
            sections.Select(s => $"## Version {s.Version}\n\n{s.Body}"));
    }

    // MARK: - Helpers

    // Finds the best Windows release: the highest Windows version that actually
    // ships an installer, preferring the combined release when the same version
    // exists as both.
    private UpdateInfo? PickLatestWindows(JsonElement releases)
    {
        var all = new List<JsonElement>();
        foreach (var r in releases.EnumerateArray())
        {
            if (r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) continue;
            all.Add(r);
        }

        // Sort by Windows semantic version descending so a newer version always
        // wins over an older one, whatever its tag style or publish date.
        //
        // This used to be two passes — every combined release first, then every
        // platform release, each ordered by publish date — which meant an older
        // combined release that happens to carry an .exe was preferred over a
        // NEWER windows-vX.Y.Z pre-release. The combined release for a build is
        // only created once both platforms have published, so between a Windows
        // build and its combined release the updater reported "up to date" while
        // a newer installer sat in the feed. macOS fixed the same bug in
        // PickLatestMac; the Windows half never got it.
        //
        // The combined-first preference survives as a tiebreak *within* one
        // version: it is the public release, and its body is the nicer
        // changelog, which also decides which copy MergedReleaseNotes keeps.
        all.Sort((a, b) =>
        {
            var av = ExtractVersion(TagOf(a));
            var bv = ExtractVersion(TagOf(b));
            var cmp = CompareVersions(bv, av);           // newest version first
            if (cmp != 0) return cmp;

            var aCombined = IsCombinedTag(TagOf(a));
            var bCombined = IsCombinedTag(TagOf(b));
            if (aCombined != bCombined) return aCombined ? -1 : 1;

            var da = a.TryGetProperty("published_at", out var pa) ? pa.GetString() ?? "" : "";
            var db = b.TryGetProperty("published_at", out var pb) ? pb.GetString() ?? "" : "";
            return string.CompareOrdinal(db, da);        // newest publish first
        });

        foreach (var rel in all)
        {
            if (!rel.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;

            var version = ExtractVersion(TagOf(rel));
            if (string.IsNullOrEmpty(version)) continue;

            JsonElement? winAsset = null;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = (asset.TryGetProperty("name", out var n) ? n.GetString() : "")?.ToLowerInvariant() ?? "";
                if (name.EndsWith(".exe") && (name.Contains("setup") || name.Contains("windows") || name.Contains("-win")))
                { winAsset = asset; break; }
            }
            if (winAsset is null)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = (asset.TryGetProperty("name", out var n) ? n.GetString() : "")?.ToLowerInvariant() ?? "";
                    if (name.EndsWith(".exe")) { winAsset = asset; break; }
                }
            }
            if (winAsset is null) continue;

            var urlStr = winAsset.Value.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            if (string.IsNullOrEmpty(urlStr) || !Uri.TryCreate(urlStr, UriKind.Absolute, out var url)) continue;

            long size = 0;
            if (winAsset.Value.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number)
                size = s.GetInt64();

            // Look for the .sha256 sidecar across every release, not just
            // this one. The public combined release intentionally only
            // ships the bare installer; sidecars live on the per-platform
            // pre-release. Walk all releases so we still get integrity
            // verification.
            var assetName = winAsset.Value.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
            Uri? sha256Uri = FindSidecarAcrossReleases(all, assetName + ".sha256");

            // Every release between what is installed and what is being
            // offered, not just this one's body — see MergedReleaseNotes.
            var notes = MergedReleaseNotes(
                all.Select(r => (
                    Version: ExtractVersion(TagOf(r)),
                    Body: r.TryGetProperty("body", out var bd) ? bd.GetString() ?? "" : "")),
                CurrentVersion,
                version);
            return new UpdateInfo(version, notes, url, sha256Uri, size);
        }
        return null;
    }

    private static string TagOf(JsonElement release) =>
        release.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";

    private static bool IsCombinedTag(string tag) =>
        tag.StartsWith("release-", StringComparison.OrdinalIgnoreCase);

    private static Uri? FindSidecarAcrossReleases(List<JsonElement> releases, string sidecarFileName)
    {
        foreach (var rel in releases)
        {
            if (!rel.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (name != sidecarFileName) continue;
                var urlStr = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrEmpty(urlStr) && Uri.TryCreate(urlStr, UriKind.Absolute, out var url))
                    return url;
            }
        }
        return null;
    }

    // Extracts the WINDOWS X.Y.Z from "windows-vX.Y.Z" or
    // "release-winX.Y.Z-macA.B.C", and "" from a tag that names only macOS.
    //
    // The macOS-only rejection matters because the two platforms version
    // independently: without it "macos-v1.9.0" reads as Windows 1.9.0, and
    // that release's changelog lands in the Windows update panel under a
    // version Windows never had.
    public static string ExtractVersion(string tag)
    {
        if (string.IsNullOrEmpty(tag)) return "";
        var lower = tag.ToLowerInvariant();
        var idx = lower.IndexOf("win", StringComparison.Ordinal);
        if (idx < 0)
        {
            if (lower.Contains("mac", StringComparison.Ordinal)) return "";
            idx = 0;
        }
        var span = lower.AsSpan(idx);
        var start = 0;
        while (start < span.Length && !char.IsDigit(span[start])) start++;
        var end = start;
        while (end < span.Length && (char.IsDigit(span[end]) || span[end] == '.')) end++;
        return start < end ? span[start..end].ToString() : "";
    }

    public static int CompareVersions(string a, string b)
    {
        var av = (a ?? "").Split('.').Select(s => int.TryParse(s, out var v) ? v : 0).ToArray();
        var bv = (b ?? "").Split('.').Select(s => int.TryParse(s, out var v) ? v : 0).ToArray();
        var len = Math.Max(av.Length, bv.Length);
        for (var i = 0; i < len; i++)
        {
            var ai = i < av.Length ? av[i] : 0;
            var bi = i < bv.Length ? bv[i] : 0;
            if (ai != bi) return ai - bi;
        }
        return 0;
    }

    // Streams a file through SHA256 and returns the lowercase hex digest.
    private static async Task<string> ComputeSHA256HexAsync(string filePath, CancellationToken ct)
    {
        using var sha = SHA256.Create();
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        var buf = new byte[64 * 1024];
        int read;
        while ((read = await fs.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            sha.TransformBlock(buf, 0, read, null, 0);
        sha.TransformFinalBlock([], 0, 0);
        return BitConverter.ToString(sha.Hash!).Replace("-", "").ToLowerInvariant();
    }

    private async Task DownloadAsync(Uri url, string destination, long expectedSize, Action<double>? onProgress, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var length = resp.Content.Headers.ContentLength;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = File.Create(destination);
        var received = await CopyAsync(src, dst, length ?? expectedSize, TimeSpan.FromSeconds(60), onProgress, ct).ConfigureAwait(false);
        if (length is { } whole && received != whole)
            throw new UpdateException($"The download ended early ({received} of {whole} bytes)");
    }

    /// <summary>
    /// Copies the download, giving up once nothing has arrived for
    /// <paramref name="stall"/>. HttpClient's own timeout ends with the response
    /// headers, so a connection that died half way kept "Downloading…" on screen
    /// for ever.
    /// </summary>
    public static async Task<long> CopyAsync(Stream src, Stream dst, long total, TimeSpan stall,
                                             Action<double>? onProgress, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        long received = 0;
        var lastReport = DateTime.UtcNow;
        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(stall);
            int read;
            try { read = await src.ReadAsync(buffer, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new UpdateException($"The download stopped: nothing arrived for {stall.TotalSeconds:0} seconds");
            }
            if (read == 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;
            var now = DateTime.UtcNow;
            if (total > 0 && (now - lastReport).TotalMilliseconds > 150)
            {
                lastReport = now;
                onProgress?.Invoke(Math.Min(1.0, (double)received / total));
            }
        }
        onProgress?.Invoke(1.0);
        return received;
    }

    // Route through LanLogger's Update channel rather than appending to
    // update.log by hand. The hand-rolled writer never rotated (the file grew
    // forever), wrote no "# Session" header, and appended outside LanLogger's
    // lock to the very file that channel owns, so the two could interleave.
    // LanLogger.Write also echoes to Debug output, so no WriteLine here.
    private static void Log(string message) =>
        LanLogger.Update("log", reason: message);
}
