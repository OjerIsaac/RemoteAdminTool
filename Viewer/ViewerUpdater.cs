using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace RemoteAdminTool.Viewer;

/// <summary>
/// Checks the relay's /api/version endpoint when the Viewer starts.
/// If a newer Viewer is available, verifies the SHA-256 hash, then replaces the EXE and relaunches.
/// </summary>
public static class ViewerUpdater
{
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// Call once after authenticated login, passing the user's AdminToken / SuperAdminToken.
    /// Requires HTTPS download URL and a valid 64-hex SHA-256 hash before applying any update.
    /// Returns true if an update was applied - caller must shut down the WPF app immediately.
    /// </summary>
    public static async Task<bool> CheckAndUpdateAsync(string relayHttpUrl, string currentVersion, string adminToken)
    {
        if (string.IsNullOrWhiteSpace(adminToken) || string.IsNullOrWhiteSpace(relayHttpUrl))
            return false;

        try
        {
            var versionUrl = $"{relayHttpUrl.TrimEnd('/')}/api/version";

            using var request = new HttpRequestMessage(HttpMethod.Get, versionUrl);
            request.Headers.TryAddWithoutValidation("X-Host-Token", adminToken);

            using var response = await _http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return false;

            var json = await response.Content.ReadAsStringAsync();
            var doc  = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("viewer",    out var verEl) ||
                !doc.RootElement.TryGetProperty("viewerUrl", out var urlEl))
                return false;

            var latestVersion = verEl.GetString() ?? currentVersion;
            var downloadUrl   = urlEl.GetString() ?? "";
            var expectedHash  = doc.RootElement.TryGetProperty("viewerSha256", out var sha) ? sha.GetString() ?? "" : "";

            if (string.IsNullOrWhiteSpace(downloadUrl) || !IsNewer(latestVersion, currentVersion))
                return false;

            return await ApplyUpdateAsync(downloadUrl, expectedHash);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> ApplyUpdateAsync(string downloadUrl, string expectedSha256)
    {
        // Enforce HTTPS download URL + mandatory valid 64-hex SHA-256 integrity hash
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var normalizedExpected = expectedSha256.Trim().ToLowerInvariant();
        if (!IsValidSha256Hex(normalizedExpected))
            return false;

        var exePath = Environment.ProcessPath
                      ?? Process.GetCurrentProcess().MainModule!.FileName!;
        var exeDir  = Path.GetDirectoryName(exePath)!;
        var newPath = Path.Combine(exeDir, "Viewer.exe.new");

        // Compute SHA-256 of currently running Viewer.exe to prevent infinite restart loops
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
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        // Never overwrite and restart if downloaded binary is identical to currently running EXE
        if (!string.IsNullOrEmpty(selfHash) && string.Equals(actualHash, selfHash, StringComparison.Ordinal))
        {
            return false;
        }

        // Strict SHA-256 verification (mandatory - fails closed on mismatch)
        if (!string.Equals(actualHash, normalizedExpected, StringComparison.Ordinal))
            return false;

        await File.WriteAllBytesAsync(newPath, bytes);

        // Pass paths strictly via environment variables to avoid PowerShell quoting/injection issues
        const string script = "for ($i = 0; $i -lt 15; $i++) { Start-Sleep -Seconds 1; try { Move-Item -Force -LiteralPath $env:RAT_UPD_SRC -Destination $env:RAT_UPD_DST -ErrorAction Stop; break } catch { } }; if (Test-Path -LiteralPath $env:RAT_UPD_DST) { Start-Process -FilePath $env:RAT_UPD_DST }";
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
