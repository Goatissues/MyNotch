using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyNotch.Services;

public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseTitle,
    string ReleaseNotes,
    string ReleasePageUrl,
    string? DownloadUrl,
    string? AssetFileName,
    long ExpectedSizeBytes,
    string? Sha256Url,
    string? ErrorMessage = null);

/// <summary>
/// Checks GitHub Releases (Goatissues/MyNotch) for newer MyNotch builds, verifies SHA-256 checksums,
/// and performs a safe atomic self-replace + auto-restart of the single-file MyNotch.exe.
/// Uses JsonDocument (zero reflection) so it stays 100% compatible with Obfuscar.
/// </summary>
public static class UpdateService
{
    public const string RepoOwner = "Goatissues";
    public const string RepoName = "MyNotch";
    private const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MyNotch-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        string currentVer = NormalizeVersionString(AppRegistrationService.GetCurrentVersion());
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            using HttpResponseMessage resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(
                    false, currentVer, currentVer, string.Empty, string.Empty, ReleasesPageUrl,
                    null, null, 0, null, "No releases published yet on GitHub.");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    false, currentVer, currentVer, string.Empty, string.Empty, ReleasesPageUrl,
                    null, null, 0, null, $"GitHub returned HTTP {(int)resp.StatusCode}.");
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out JsonElement tagEl) ? (tagEl.GetString() ?? string.Empty) : string.Empty;
            string latestVer = NormalizeVersionString(tag);
            string title = root.TryGetProperty("name", out JsonElement nameEl) ? (nameEl.GetString() ?? $"MyNotch v{latestVer}") : $"MyNotch v{latestVer}";
            string notes = root.TryGetProperty("body", out JsonElement bodyEl) ? (bodyEl.GetString() ?? string.Empty).Trim() : string.Empty;
            string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlEl) ? (urlEl.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;

            string? exeUrl = null;
            string? exeName = null;
            long exeSize = 0;
            string? zipUrl = null;
            string? zipName = null;
            long zipSize = 0;
            string? shaUrl = null;

            if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assets.EnumerateArray())
                {
                    string aName = asset.TryGetProperty("name", out JsonElement an) ? (an.GetString() ?? string.Empty) : string.Empty;
                    string aUrl = asset.TryGetProperty("browser_download_url", out JsonElement au) ? (au.GetString() ?? string.Empty) : string.Empty;
                    long aSize = asset.TryGetProperty("size", out JsonElement asz) && asz.TryGetInt64(out long s) ? s : 0;
                    if (string.IsNullOrWhiteSpace(aName) || string.IsNullOrWhiteSpace(aUrl)) continue;

                    if (aName.Equals("MyNotch.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = aUrl;
                        exeName = aName;
                        exeSize = aSize;
                    }
                    else if (aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                             aName.Contains("MyNotch", StringComparison.OrdinalIgnoreCase))
                    {
                        zipUrl = aUrl;
                        zipName = aName;
                        zipSize = aSize;
                    }
                    else if (aName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                    {
                        shaUrl = aUrl;
                    }
                }
            }

            string? dlUrl = exeUrl ?? zipUrl;
            string? dlName = exeName ?? zipName;
            long dlSize = exeUrl is not null ? exeSize : zipSize;
            bool isNewer = IsNewerVersion(latestVer, currentVer);

            return new UpdateCheckResult(
                IsUpdateAvailable: isNewer && !string.IsNullOrWhiteSpace(dlUrl),
                CurrentVersion: currentVer,
                LatestVersion: string.IsNullOrWhiteSpace(latestVer) ? currentVer : latestVer,
                ReleaseTitle: title,
                ReleaseNotes: notes,
                ReleasePageUrl: htmlUrl,
                DownloadUrl: dlUrl,
                AssetFileName: dlName,
                ExpectedSizeBytes: dlSize,
                Sha256Url: shaUrl);
        }
        catch (TaskCanceledException)
        {
            return new UpdateCheckResult(false, currentVer, currentVer, string.Empty, string.Empty, ReleasesPageUrl, null, null, 0, null, "Update check timed out.");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, currentVer, currentVer, string.Empty, string.Empty, ReleasesPageUrl, null, null, 0, null, $"Could not check for updates: {ex.Message}");
        }
    }

    public static async Task<(bool Ok, string Message)> DownloadAndApplyUpdateAsync(
        UpdateCheckResult update,
        IProgress<(int Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl) || string.IsNullOrWhiteSpace(update.AssetFileName))
        {
            return (false, "No downloadable MyNotch binary was found on this GitHub release.");
        }

        if (!IsTrustedGitHubHttpsUrl(update.DownloadUrl))
        {
            return (false, "Update download URL is not a trusted GitHub HTTPS address.");
        }

        if (string.IsNullOrWhiteSpace(update.Sha256Url) || !IsTrustedGitHubHttpsUrl(update.Sha256Url))
        {
            return (false, "Release is missing a trusted SHA-256 checksum file. Update cancelled for your safety.");
        }

        string safeAssetName = Path.GetFileName(update.AssetFileName);
        if (string.IsNullOrWhiteSpace(safeAssetName))
        {
            return (false, "Invalid update asset filename.");
        }

        string? currentExePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExePath) ||
            !currentExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(currentExePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Auto-install only runs from a published MyNotch.exe. Download manually from GitHub Releases.");
        }

        if (!IsSafeBatchPath(currentExePath))
        {
            return (false, "Current executable path contains characters unsupported by the updater. Update manually from GitHub Releases.");
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"MyNotch_Update_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string downloadDest = Path.Combine(tempDir, safeAssetName);
            progress?.Report((2, $"Downloading v{update.LatestVersion}…"));

            using (HttpResponseMessage resp = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                if (resp.RequestMessage?.RequestUri is Uri finalUri && !IsTrustedGitHubHttpsUrl(finalUri.AbsoluteUri))
                {
                    return (false, "Update download redirected to an untrusted host. Update cancelled.");
                }

                long totalBytes = resp.Content.Headers.ContentLength ?? update.ExpectedSizeBytes;
                await using Stream netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = new FileStream(downloadDest, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                byte[] buffer = new byte[81920];
                long readTotal = 0;
                int lastPct = -1;
                int n;
                while ((n = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    readTotal += n;
                    if (totalBytes > 0)
                    {
                        int pct = Math.Clamp((int)(readTotal * 86 / totalBytes) + 2, 2, 88);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            double mbDone = readTotal / (1024.0 * 1024.0);
                            double mbTot = totalBytes / (1024.0 * 1024.0);
                            progress?.Report((pct, $"Downloading v{update.LatestVersion}… {mbDone:0.0} / {mbTot:0.0} MB"));
                        }
                    }
                }
            }

            string newExePath = downloadDest;
            if (downloadDest.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report((90, "Extracting update package…"));
                string extractedExe = Path.Combine(tempDir, "MyNotch_new.exe");
                using (ZipArchive archive = ZipFile.OpenRead(downloadDest))
                {
                    ZipArchiveEntry? exeEntry = archive.Entries.FirstOrDefault(e =>
                        string.Equals(Path.GetFileName(e.FullName), "MyNotch.exe", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(e.Name));
                    if (exeEntry is null)
                    {
                        return (false, "Downloaded ZIP did not contain MyNotch.exe.");
                    }

                    exeEntry.ExtractToFile(extractedExe, overwrite: true);
                }

                newExePath = extractedExe;
            }

            progress?.Report((94, "Verifying SHA-256 integrity…"));
            string shaText = await Http.GetStringAsync(update.Sha256Url, ct).ConfigureAwait(false);
            string expectedHash = ExtractHexHash(shaText);
            if (string.IsNullOrWhiteSpace(expectedHash) || expectedHash.Length != 64)
            {
                return (false, "SHA-256 checksum file was empty or malformed. Update cancelled for your safety.");
            }

            string actualHash = ComputeFileSha256(newExePath);
            if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
            {
                return (false, "SHA-256 verification failed. Update cancelled for your safety.");
            }

            if (!IsSafeBatchPath(newExePath) || !IsSafeBatchPath(tempDir))
            {
                return (false, "Temporary update path contains unsupported characters. Update cancelled.");
            }

            progress?.Report((98, "Applying update and restarting MyNotch…"));

            string scriptPath = Path.Combine(tempDir, "apply_update.cmd");
            int pid = Environment.ProcessId;
            string[] scriptLines =
            {
                "@echo off",
                "setlocal",
                $"set \"PID={pid}\"",
                $"set \"SRC={newExePath}\"",
                $"set \"DST={currentExePath}\"",
                $"set \"BAK={currentExePath}.bak\"",
                $"set \"TMPDIR={tempDir}\"",
                ":waitloop",
                "tasklist /FI \"PID eq %PID%\" 2>NUL | find \"%PID%\" >NUL",
                "if \"%ERRORLEVEL%\"==\"0\" (",
                "  timeout /t 1 /nobreak >NUL",
                "  goto waitloop",
                ")",
                "if exist \"%BAK%\" del /f /q \"%BAK%\" >NUL 2>&1",
                "move /y \"%DST%\" \"%BAK%\" >NUL 2>&1",
                "copy /y \"%SRC%\" \"%DST%\" >NUL 2>&1",
                "if errorlevel 1 (",
                "  if exist \"%BAK%\" move /y \"%BAK%\" \"%DST%\" >NUL 2>&1",
                "  start \"\" \"%DST%\"",
                "  exit /b 1",
                ")",
                "if exist \"%BAK%\" del /f /q \"%BAK%\" >NUL 2>&1",
                "start \"\" \"%DST%\"",
                "timeout /t 2 /nobreak >NUL",
                "rmdir /s /q \"%TMPDIR%\" >NUL 2>&1"
            };

            File.WriteAllText(scriptPath, string.Join("\r\n", scriptLines) + "\r\n", Encoding.ASCII);

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{scriptPath}\"\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            return (true, "Restarting to finish update…");
        }
        catch (OperationCanceledException)
        {
            TryDeleteDir(tempDir);
            return (false, "Update cancelled.");
        }
        catch (Exception ex)
        {
            TryDeleteDir(tempDir);
            return (false, $"Update failed: {ex.Message}");
        }
    }

    public static string NormalizeVersionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "1.0.0";
        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        int plusIdx = s.IndexOf('+');
        if (plusIdx >= 0) s = s[..plusIdx];
        int dashIdx = s.IndexOf('-');
        if (dashIdx >= 0) s = s[..dashIdx];
        return string.IsNullOrWhiteSpace(s) ? "1.0.0" : s;
    }

    public static bool IsNewerVersion(string latestRaw, string currentRaw)
    {
        if (!TryParseComparableVersion(latestRaw, out Version? latest)) return false;
        if (!TryParseComparableVersion(currentRaw, out Version? current)) return false;
        return latest > current;
    }

    private static bool TryParseComparableVersion(string raw, out Version? version)
    {
        string norm = NormalizeVersionString(raw);
        string[] parts = norm.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) norm += ".0.0";
        else if (parts.Length == 2) norm += ".0";
        return Version.TryParse(norm, out version);
    }

    private static string ExtractHexHash(string text)
    {
        foreach (string token in text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length == 64 && token.All(c => Uri.IsHexDigit(c)))
            {
                return token;
            }
        }
        return string.Empty;
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static bool IsTrustedGitHubHttpsUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        string host = uri.Host;
        return string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "api.github.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeBatchPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        foreach (char ch in path)
        {
            if (ch < 0x20 || ch is '"' or '&' or '|' or '<' or '>' or '^' or '%')
            {
                return false;
            }
        }
        return true;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}