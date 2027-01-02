// AuxWorkspaceCore/ProfileSnapshot.cs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace AuxWorkspaceCore;

public enum BrowserKind
{
 Chrome,
 Brave,
 Edge
}

/// <summary>
/// Creates a snapshot of a Chromium browser profile so a browser launched
/// in the auxiliary workspace inherits every login/session/cookie/password.
/// Works because the auxiliary desktop runs under the SAME user - same
/// DPAPI scope - so the encrypted cookie/password keys decrypt natively.
/// Zero extra crypto code.
///
/// The snapshot is a POINT-IN-TIME COPY: logins made in the auxiliary
/// session write to the snapshot only and do not sync back to the live
/// profile.
/// </summary>
public static class ProfileSnapshot
{
 // Pure cache - none of these hold logins, cookies, passwords or
 // extensions. Skipping them cuts a 5-10 GB profile to ~50-300 MB.
 private static readonly string[] SkipDirs =
 {
 "Cache", "Cache_Data", "Code Cache", "GPUCache",
 "GrShaderCache", "ShaderCache", "Crashpad", "Crash Reports",
 "Safe Browsing", "component_crx_cache", "extensions_crx_cache",
 "OptimizationGuide", "PlatformNotifications", "Service Worker",
 "VideoDecodeStats", "Media Cache", "Download Service",
 "Site Characteristics Database", "browser_metrics_import"
 };

 public static string SourceDir(BrowserKind b) => Path.Combine(
 Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
 b switch
 {
 BrowserKind.Chrome => @"Google\Chrome\User Data",
 BrowserKind.Brave => @"BraveSoftware\Brave-Browser\User Data",
 _ => @"Microsoft\Edge\User Data"
 });

 public static string DefaultDest(BrowserKind b) => Path.Combine(
 Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
 "aux_workspace_profiles",
 b.ToString());

 public static string ExePath(BrowserKind b) => b switch
 {
 BrowserKind.Chrome => @"C:\Program Files\Google\Chrome\Application\chrome.exe",
 BrowserKind.Brave => @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe",
 _ => @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
 };

 public static string ProcessName(BrowserKind b) => b switch
 {
 BrowserKind.Chrome => "chrome",
 BrowserKind.Brave => "brave",
 _ => "msedge"
 };

 /// <summary>
 /// Gracefully close the browser. Its SQLite databases (Login Data,
 /// Cookies, Web Data) are exclusively locked while running - a live
 /// copy risks torn pages and a corrupt snapshot.
 /// </summary>
 public static void CloseBrowser(BrowserKind b)
 {
 string name = ProcessName(b);
 Process[] procs = Process.GetProcessesByName(name);
 if (procs.Length == 0)
 return;

 foreach (Process p in procs)
 {
 try { _ = p.CloseMainWindow(); }
 catch { /* already gone */ }
 }

 foreach (Process p in procs)
 {
 try
 {
 if (!p.WaitForExit(10000))
 p.Kill(entireProcessTree: true);
 }
 catch { /* exited between checks */ }
 finally { p.Dispose(); }
 }
 }

 public static bool IsRunning(BrowserKind b)
 => Process.GetProcessesByName(ProcessName(b)).Length > 0;

 /// <summary>
 /// Copy the profile tree. Reuses an existing snapshot unless
 /// <paramref name="fresh"/> is set (a refresh overwrites logins made
 /// during previous auxiliary sessions).
 /// </summary>
 public static (int Files, long Bytes, int Failed) Create(
 BrowserKind b, string? dest = null, bool fresh = false, bool closeBrowserFirst = true)
 {
 string src = SourceDir(b);
 string dst = dest ?? DefaultDest(b);

 if (!Directory.Exists(src))
 throw new DirectoryNotFoundException($"Profile not found: {src}");

 if (Directory.Exists(dst))
 {
 if (!fresh)
 return (0, 0, 0); // reuse existing snapshot - keeps aux-session logins

 DeleteTree(dst);
 }

 if (closeBrowserFirst)
 CloseBrowser(b);

 Directory.CreateDirectory(dst);
 int files = 0, failed = 0;
 long bytes = 0;
 CopyTree(src, dst, ref files, ref bytes, ref failed);
 return (files, bytes, failed);
 }

 /// <summary>Launch command for the auxiliary desktop using the snapshot.</summary>
 public static string BuildLaunchCommand(BrowserKind b, string? url = null)
 {
 string dest = DefaultDest(b);
 string cmd = $"\"{ExePath(b)}\" --user-data-dir=\"{dest}\" --no-first-run " +
 "--disable-features=ChromeWhatsNewUI";
 if (!string.IsNullOrWhiteSpace(url))
 cmd += $" \"{url}\"";
 return cmd;
 }

 private static void CopyTree(string srcDir, string dstDir, ref int files, ref long bytes, ref int failed)
 {
 Directory.CreateDirectory(dstDir);

 foreach (string srcFile in Directory.EnumerateFiles(srcDir))
 {
 string dstFile = Path.Combine(dstDir, Path.GetFileName(srcFile));
 try
 {
 File.Copy(srcFile, dstFile, overwrite: true);
 files++;
 bytes += new FileInfo(srcFile).Length;
 }
 catch (IOException)
 {
 failed++;
 }
 catch (UnauthorizedAccessException)
 {
 failed++;
 }
 }

 foreach (string srcSub in Directory.EnumerateDirectories(srcDir))
 {
 string name = Path.GetFileName(srcSub);
 bool skip = false;
 foreach (string s in SkipDirs)
 {
 if (string.Equals(s, name, StringComparison.OrdinalIgnoreCase))
 {
 skip = true;
 break;
 }
 }
 if (skip)
 continue;

 CopyTree(srcSub, Path.Combine(dstDir, name), ref files, ref bytes, ref failed);
 }
 }

 private static void DeleteTree(string path)
 {
 foreach (string sub in Directory.EnumerateDirectories(path))
 {
 DeleteTree(sub);
 }
 foreach (string f in Directory.EnumerateFiles(path))
 {
 File.SetAttributes(f, FileAttributes.Normal);
 File.Delete(f);
 }
 Directory.Delete(path, recursive: true);
 }
}