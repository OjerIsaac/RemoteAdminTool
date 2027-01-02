using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Serilog;

namespace RemoteAdminTool.Host;

/// <summary>
/// Checks the relay's /api/version endpoint on startup and periodically while idle.
/// If a newer Host version is available, verifies the SHA-256 hash of the download,
/// then replaces this EXE and relaunches.
/// Returns true if an update was applied (caller should exit immediately after).
/// </summary>
public static class AutoUpdater
{
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// Call this at startup or when idle.
    /// Returns true if the process is being replaced - caller must exit immediately.
    /// </summary>
    public static async Task<bool> CheckAndUpdateAsync(string relayHttpUrl, string currentVersion, string authToken)
    {
        try
        {
            Log.Information("[Updater] Checking for updates (current: v{CurrentVersion})...", currentVersion);

            var versionUrl = $"{relayHttpUrl.TrimEnd('/')}/api/version";

            using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, versionUrl);
            request.Headers.TryAddWithoutValidation("X-Host-Token", authToken);

            using var response = await _http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                Log.Warning("[Updater] Version check returned {StatusCode} - skipping.", (int)response.StatusCode);
                return false;
            }

            var json = await response.Content.ReadAsStringAsync();
            var doc  = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("host",    out var hostVerEl) ||
                !doc.RootElement.TryGetProperty("hostUrl", out var hostUrlEl))
            {
                Log.Warning("[Updater] Version endpoint missing expected fields - skipping.");
                return false;
            }

            var latestVersion = hostVerEl.GetString() ?? currentVersion;
            var downloadUrl   = hostUrlEl.GetString() ?? "";
            var expectedHash  = doc.RootElement.TryGetProperty("hostSha256", out var sha) ? sha.GetString() ?? "" : "";

            if (string.IsNullOrWhiteSpace(downloadUrl))
            {
                Log.Information("[Updater] No download URL configured - skipping.");
                return false;
            }

            if (!IsNewer(latestVersion, currentVersion))
            {
                Log.Information("[Updater] Up to date (v{CurrentVersion}).", currentVersion);
                return false;
            }

            Log.Information("[Updater] New version available: v{LatestVersion}. Downloading...", latestVersion);
            return await ApplyUpdateAsync(downloadUrl, expectedHash);
        }
        catch (Exception ex)
        {
            // Never crash the app over a failed update check
            Log.Warning("[Updater] Update check failed: {Message}", ex.Message);
            return false;
        }
    }

    private static async Task<bool> ApplyUpdateAsync(string downloadUrl, string expectedSha256)
    {
        // Enforce HTTPS download URL + mandatory valid 64-hex SHA-256 integrity hash
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            Log.Warning("[Updater] Refusing non-HTTPS update URL.");
            return false;
        }

        var normalizedExpected = expectedSha256.Trim().ToLowerInvariant();
        if (!IsValidSha256Hex(normalizedExpected))
        {
            Log.Warning("[Updater] Refusing update because HOST_EXE_SHA256 is missing or malformed.");
            return false;
        }

        var exePath = Environment.ProcessPath
                      ?? System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName!;
        var exeDir  = Path.GetDirectoryName(exePath)!;
        var newPath = Path.Combine(exeDir, "Host.exe.new");

        // Compute SHA-256 of currently running Host.exe to prevent infinite restart loops
        // if the server's target binary is already identical to what we are running.
        var selfHash = string.Empty;
        if (File.Exists(exePath))
        {
            await using var selfStream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            selfHash = Convert.ToHexString(await SHA256.HashDataAsync(selfStream)).ToLowerInvariant();
        }

        if (string.Equals(selfHash, normalizedExpected, StringComparison.Ordinal))
        {
            return false; // Already running the exact target binary!
        }

        var bytes = await _http.GetByteArrayAsync(uri);
        Log.Information("[Updater] Downloaded {SizeKb:N0} KB.", bytes.Length / 1024);

        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        // Never overwrite and restart if downloaded binary is identical to currently running EXE
        if (!string.IsNullOrEmpty(selfHash) && string.Equals(actualHash, selfHash, StringComparison.Ordinal))
        {
            return false;
        }

        // Strict SHA-256 verification (mandatory - fails closed on mismatch)
        if (!string.Equals(actualHash, normalizedExpected, StringComparison.Ordinal))
        {
            Log.Warning("[Updater] Hash mismatch! Expected {Expected}, got {Actual}. Aborting update.", normalizedExpected, actualHash);
            return false;
        }
        Log.Information("[Updater] Hash verified OK.");

        await File.WriteAllBytesAsync(newPath, bytes);

        // Persist the updated EXE's SHA-256 in Registry so this machine keeps its original Sub-Admin
        // LicenseKeyHash & HostToken across ALL future reboots (until a different Sub-Admin EXE is manually installed).
        HostCredentials.MarkPreserveOnUpdate(actualHash);

        // Pass paths strictly via environment variables to avoid PowerShell quoting/injection issues
        const string script = "for ($i = 0; $i -lt 15; $i++) { Start-Sleep -Seconds 1; try { Move-Item -Force -LiteralPath $env:RAT_UPD_SRC -Destination $env:RAT_UPD_DST -ErrorAction Stop; break } catch { } }; if (Test-Path -LiteralPath $env:RAT_UPD_DST) { try { Start-Process -FilePath $env:RAT_UPD_DST -ErrorAction Stop } catch { Start-Process -FilePath $env:RAT_UPD_DST -Verb RunAs } }";
        var psi = new ProcessStartInfo
        {
            FileName        = "powershell.exe",
            Arguments       = $"-NoProfile -WindowStyle Hidden -NonInteractive -Command \"{script}\"",
            CreateNoWindow  = true,
            UseShellExecute = false,
            WindowStyle     = ProcessWindowStyle.Hidden
        };
        psi.Environment["RAT_UPD_SRC"] = newPath;
        psi.Environment["RAT_UPD_DST"] = exePath;
        Process.Start(psi);
        Log.Information("[Updater] Update applied - relaunching...");
        return true;
    }

    private static bool IsValidSha256Hex(string s)
    {
        if (s.Length != 64) return false;
        foreach (var c in s)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        }
        return true;
    }

    private static bool IsNewer(string candidate, string current)
    {
        if (Version.TryParse(candidate, out var cand) &&
            Version.TryParse(current,   out var cur))
            return cand > cur;
        return string.Compare(candidate, current, StringComparison.Ordinal) > 0;
    }
}
