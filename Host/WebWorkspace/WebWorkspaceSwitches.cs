namespace RemoteAdminTool.Host.WebWorkspace;

/// <summary>
/// Central test/production switches for the Web Workspace host-side UI.
/// Consent auto-approve is separate: ConsentDialog.AutoApproveAllConsent.
///
/// TEST BUILD DEFAULTS (local testing):
///   - Browser window hidden from the Host user (runs fully off-screen).
///   - Banner strip disabled.
///   - All consent auto-approved (ConsentDialog.AutoApproveAllConsent = true).
///
/// PRODUCTION: set HideBrowserWindowFromHost = false, ShowBanner = true,
/// and ConsentDialog.AutoApproveAllConsent = false.
/// </summary>
public static class WebWorkspaceSwitches
{
    /// <summary>
    /// true  = the side-by-side browser window is launched completely off-screen.
    ///         The Host user sees nothing (no window, no taskbar button), but CDP
    ///         screencast streaming and remote input keep working identically.
    /// false = original visible side-by-side behavior (right half of the screen).
    /// </summary>
    public static bool HideBrowserWindowFromHost = true;

    /// <summary>
    /// false = the Web Workspace banner strip never appears on the Host desktop,
    ///         even when other code calls Show() or UpdateState() on it
    ///         (enforced inside WebWorkspaceBannerForm.SetVisibleCore).
    /// true  = original always-visible banner behavior.
    /// </summary>
    public static bool ShowBanner = false;
}
