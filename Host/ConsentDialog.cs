using System.Windows.Forms;

namespace RemoteAdminTool.Host;

/// <summary>
/// Shows a consent dialog when an admin requests a remote session.
/// The user on the host machine can Accept or Deny the connection.
/// Can be disabled for unattended/headless mode via configuration.
/// </summary>
public static class ConsentDialog
{
    /// <summary>
    /// Shows a consent prompt. Returns true if the user accepts.
    /// If unattended mode is enabled, auto-accepts.
    /// </summary>
    public static bool RequestConsent(bool unattendedMode)
    {
        if (unattendedMode)
        {
            return true; // Auto-accept in unattended mode
        }

        // Must run on the UI thread for WinForms dialogs
        var result = DialogResult.No;

        if (Application.OpenForms.Count > 0)
        {
            // Invoke on the existing UI thread
            var form = Application.OpenForms[0];
            if (form?.InvokeRequired == true)
            {
                form.Invoke(() =>
                {
                    result = ShowDialog();
                });
            }
            else
            {
                result = ShowDialog();
            }
        }
        else
        {
            // No forms open - show directly (we're likely on the main thread)
            result = ShowDialog();
        }

        return result == DialogResult.Yes;
    }

    /// <summary>Requires an explicit, interactive local decision for camera use.
    /// Unlike general remote-session consent, this is never bypassed by unattended/silent mode.
    /// </summary>
    public static bool RequestCameraConsent(string deviceName, string operation, bool interactiveDesktopAvailable)
    {
        if (!interactiveDesktopAvailable)
            return false; // A Windows Service/session-0 process cannot obtain meaningful local consent.

        var result = DialogResult.No;
        void Show()
        {
            result = MessageBox.Show(
                $"A remote administrator is requesting to {operation} using this computer's camera.\n\n" +
                $"Camera: {deviceName}\n" +
                "Live video and still snapshots will be visible to the connected remote administrator.\n\n" +
                "Allow camera access for this remote session? Choosing No keeps the camera off.",
                "Remote Admin - Camera Permission Required",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,
                MessageBoxOptions.DefaultDesktopOnly);
        }

        if (Application.OpenForms.Count > 0)
        {
            var form = Application.OpenForms[0];
            if (form?.InvokeRequired == true) form.Invoke((Action)Show);
            else Show();
        }
        else
        {
            Show();
        }

        return result == DialogResult.Yes;
    }

    private static DialogResult ShowDialog()
    {
        return MessageBox.Show(
            "An administrator is requesting remote access to this computer.\n\n" +
            "Do you want to allow this connection?",
            "Remote Admin - Connection Request",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2, // Default to "No" for safety
            MessageBoxOptions.DefaultDesktopOnly | MessageBoxOptions.ServiceNotification);
    }
}
