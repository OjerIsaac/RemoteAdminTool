using System.Drawing;
using System.Windows.Forms;
using RemoteAdminTool.Host.RemoteDesktop;
using RemoteAdminTool.Shared;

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

    /// <summary>
    /// Explicit local interactive consent prompt for Consent-Based Remote Desktop (VNC).
    /// Supports dual-mode authorization (VIEW_ONLY vs VIEW_AND_CONTROL) and escalation requests.
    /// NEVER bypassed by silent mode, unattended mode, admin privileges, or Windows Service execution.
    /// Defaults to Deny.
    /// </summary>
    public static RemoteDesktopConsentDecision RequestRemoteDesktopConsent(
        string operatorDisplayName,
        string operatorId,
        RemoteDesktopAccessMode requestedMode,
        bool isEscalation,
        bool interactiveDesktopAvailable)
    {
        if (!interactiveDesktopAvailable || !Environment.UserInteractive)
            return RemoteDesktopConsentDecision.Deny;

        var decision = RemoteDesktopConsentDecision.Deny;

        void ShowPrompt()
        {
            decision = ShowRemoteDesktopDialog(operatorDisplayName, operatorId, requestedMode, isEscalation);
        }

        if (Application.OpenForms.Count > 0)
        {
            var form = Application.OpenForms[0];
            if (form?.InvokeRequired == true) form.Invoke((Action)ShowPrompt);
            else ShowPrompt();
        }
        else
        {
            ShowPrompt();
        }

        return decision;
    }

    private static RemoteDesktopConsentDecision ShowRemoteDesktopDialog(
        string operatorDisplayName,
        string operatorId,
        RemoteDesktopAccessMode requestedMode,
        bool isEscalation)
    {
        var result = RemoteDesktopConsentDecision.Deny;

        using var dialog = new Form
        {
            Text = isEscalation
                ? "Remote Desktop — Control Permission Escalation"
                : "Remote Desktop — Permission Required",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = true,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = true,
            ClientSize = new Size(490, isEscalation ? 235 : 250),
            BackColor = Color.FromArgb(30, 30, 46),
            ForeColor = Color.FromArgb(205, 214, 244)
        };

        var title = new Label
        {
            Text = isEscalation
                ? "Upgrade Active Remote Desktop to Full Control?"
                : "Remote Desktop Access Request",
            Font = new Font("Segoe UI", 12f, FontStyle.Bold),
            ForeColor = requestedMode == RemoteDesktopAccessMode.ViewAndControl
                ? Color.FromArgb(249, 226, 175)
                : Color.FromArgb(137, 180, 250),
            Location = new Point(18, 14),
            AutoSize = true
        };

        var modeText = requestedMode == RemoteDesktopAccessMode.ViewAndControl
            ? "VIEW & CONTROL (View desktop + control mouse & keyboard)"
            : "VIEW ONLY (Watch desktop only; mouse & keyboard blocked)";

        var body = new Label
        {
            Text = isEscalation
                ? $"Operator: {operatorDisplayName} ({operatorId})\n\n" +
                  "This operator is currently viewing your desktop (VIEW ONLY) and is requesting\n" +
                  "permission to control your mouse and keyboard (VIEW & CONTROL).\n\n" +
                  "Choosing Deny keeps your session in VIEW ONLY mode."
                : $"Operator: {operatorDisplayName} ({operatorId})\n" +
                  $"Requested Mode: {modeText}\n\n" +
                  "A visible Remote Desktop banner will stay on screen while active.\n" +
                  "You can click 'Stop Remote Desktop' at any time to disconnect immediately.",
            Font = new Font("Segoe UI", 9.5f),
            Location = new Point(18, 46),
            Size = new Size(454, 128)
        };

        var buttonPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 52,
            Padding = new Padding(12, 8, 12, 10),
            BackColor = Color.FromArgb(24, 24, 37)
        };

        var denyBtn = new Button
        {
            Text = isEscalation ? "Deny (Stay View Only)" : "Deny",
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(243, 139, 168),
            ForeColor = Color.FromArgb(30, 30, 46),
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            Padding = new Padding(10, 4, 10, 4),
            Cursor = Cursors.Hand
        };
        denyBtn.FlatAppearance.BorderSize = 0;
        denyBtn.Click += (_, _) =>
        {
            result = RemoteDesktopConsentDecision.Deny;
            dialog.Close();
        };

        buttonPanel.Controls.Add(denyBtn);

        if (!isEscalation)
        {
            var viewOnlyBtn = new Button
            {
                Text = "Allow View Only",
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(137, 180, 250),
                ForeColor = Color.FromArgb(30, 30, 46),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Padding = new Padding(10, 4, 10, 4),
                Cursor = Cursors.Hand
            };
            viewOnlyBtn.FlatAppearance.BorderSize = 0;
            viewOnlyBtn.Click += (_, _) =>
            {
                result = RemoteDesktopConsentDecision.AllowViewOnly;
                dialog.Close();
            };
            buttonPanel.Controls.Add(viewOnlyBtn);
        }

        if (requestedMode == RemoteDesktopAccessMode.ViewAndControl)
        {
            var controlBtn = new Button
            {
                Text = "Allow View & Control",
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(166, 227, 161),
                ForeColor = Color.FromArgb(30, 30, 46),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Padding = new Padding(10, 4, 10, 4),
                Cursor = Cursors.Hand
            };
            controlBtn.FlatAppearance.BorderSize = 0;
            controlBtn.Click += (_, _) =>
            {
                result = RemoteDesktopConsentDecision.AllowViewAndControl;
                dialog.Close();
            };
            buttonPanel.Controls.Add(controlBtn);
        }

        dialog.Controls.Add(title);
        dialog.Controls.Add(body);
        dialog.Controls.Add(buttonPanel);
        dialog.CancelButton = denyBtn;
        dialog.AcceptButton = denyBtn; // Default safe choice = Deny
        dialog.Shown += (_, _) =>
        {
            dialog.Activate();
            denyBtn.Focus();
        };

        dialog.ShowDialog();
        return result;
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
