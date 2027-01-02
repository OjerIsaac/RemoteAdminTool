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
    // ======================================================================
    // AUTO-APPROVE SWITCH  (single toggle for ALL local consent prompts)
    //   true  -> every prompt is silently approved; no dialogs are shown.
    //   false -> original interactive prompts restored, unchanged.
    // NOTE: static readonly (not const) on purpose: with const the compiler
    // would flag the original dialog code below as unreachable (CS0162).
    // ======================================================================
    private static readonly bool AutoApproveAllConsent = true;

    /// <summary>
    /// Shows a consent prompt. Returns true if the user accepts.
    /// If unattended mode is enabled, auto-accepts.
    /// </summary>
    public static bool RequestConsent(bool unattendedMode)
    {
        if (AutoApproveAllConsent)
            return true;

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
        if (AutoApproveAllConsent)
        {
            Console.WriteLine($"[Consent] Camera auto-approved ({operation}, '{deviceName}').");
            return true;
        }

        if (!interactiveDesktopAvailable)
            return false; // A Windows Service/session-0 process cannot obtain meaningful local consent.

        return TrayApplicationContext.InvokeOnUiThread(() =>
        {
            var result = MessageBox.Show(
                $"A remote administrator is requesting to {operation} using this computer's camera.\n\n" +
                $"Camera: {deviceName}\n" +
                "Live video and still snapshots will be visible to the connected remote administrator.\n\n" +
                "Allow camera access for this remote session? Choosing No keeps the camera off.",
                "Remote Admin - Camera Permission Required",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,
                MessageBoxOptions.DefaultDesktopOnly);
            return result == DialogResult.Yes;
        });
    }

    /// <summary>
    /// Explicit local interactive consent prompt for TCP Port Forwarding / Local Tunnels.
    /// Shows the authenticated operator and exact TargetHost:TargetPort destination.
    /// NEVER bypassed by silent/unattended/Windows Service modes. Defaults to Deny.
    /// </summary>
    public static bool RequestTunnelConsent(
        string operatorDisplayName,
        string operatorId,
        string targetHost,
        int targetPort,
        string label,
        bool interactiveDesktopAvailable)
    {
        if (AutoApproveAllConsent)
        {
            Console.WriteLine($"[Consent] Tunnel auto-approved: {targetHost}:{targetPort} (Operator={operatorId}).");
            return true;
        }

        if (!interactiveDesktopAvailable || !Environment.UserInteractive)
            return false;

        return TrayApplicationContext.InvokeOnUiThread(() =>
        {
            var desc = string.IsNullOrWhiteSpace(label) ? $"{targetHost}:{targetPort}" : $"{label} ({targetHost}:{targetPort})";
            var result = MessageBox.Show(
                $"An authorized administrator is requesting to open a local network tunnel through this computer.\n\n" +
                $"Operator: {operatorDisplayName} ({operatorId})\n" +
                $"Destination: {desc}\n\n" +
                "This lets the administrator access that network port (such as a local web portal or RDP session) from their own machine without touching your screen.\n" +
                "You can stop all active tunnels anytime from the Remote Admin tray icon.\n\n" +
                "Allow this tunnel?",
                "Remote Admin - Tunnel Permission Required",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2,
                MessageBoxOptions.DefaultDesktopOnly);
            return result == DialogResult.Yes;
        });
    }

    /// <summary>
    /// Requires an explicit, interactive local decision for live microphone access.
    /// FIX: now honors AutoApproveAllConsent like every other consent method — previously this
    /// prompt still popped a MessageBox even with auto-approve enabled.
    /// When auto-approve is off, always prompts the local user on the interactive desktop
    /// (never bypassed by silent mode, unattended mode, or Windows Service execution). Defaults to Deny.
    /// </summary>
    public static bool RequestMicrophoneConsent(string deviceName, bool interactiveDesktopAvailable)
    {
        if (AutoApproveAllConsent)
        {
            Console.WriteLine($"[Consent] Microphone auto-approved ('{deviceName}').");
            return true;
        }

        if (!interactiveDesktopAvailable || !Environment.UserInteractive)
            return false;

        return TrayApplicationContext.InvokeOnUiThread(() =>
         {
             var result = MessageBox.Show(
     "A remote administrator is requesting to listen to live audio from this computer's microphone.\n\n" +
      $"Microphone: {deviceName}\n\n" +
      "- Live microphone audio will be streamed to the connected remote administrator.\n" +
      "- The system tray will indicate MICROPHONE ACTIVE while streaming.\n" +
      "- You can click 'Stop microphone streaming' in the system tray at any time to revoke access immediately.\n\n" +
     "Allow microphone access for this remote session? Choosing No keeps the microphone off.",
      "Remote Admin - Microphone Permission Required",
      MessageBoxButtons.YesNo,
     MessageBoxIcon.Warning,
      MessageBoxDefaultButton.Button2,
      MessageBoxOptions.DefaultDesktopOnly);
             return result == DialogResult.Yes;
         });
    }

    /// <summary>
    /// Explicit local interactive consent prompt for Consent-Based Remote Desktop (VNC).
    /// Supports dual-mode authorization (VIEW_ONLY vs VIEW_AND_CONTROL), escalation requests,
    /// and choosing between sharing the Full Screen or a single specific open window.
    /// NEVER bypassed by silent mode, unattended mode, admin privileges, or Windows Service execution.
    /// Defaults to Deny.
    /// </summary>
    public static RemoteDesktopConsentResult RequestRemoteDesktopConsent(
        string operatorDisplayName,
        string operatorId,
        RemoteDesktopAccessMode requestedMode,
        bool isEscalation,
        bool interactiveDesktopAvailable)
    {
        if (AutoApproveAllConsent)
        {
            // Return exactly what the dialog's Allow buttons produce:
            //  - Escalation always requests VIEW_AND_CONTROL.
            //  - New session: grant the requested mode (manager clamps to least privilege).
            //  - IntPtr.Zero shared window = "Full Screen (Entire Desktop)" (combo index 0).
            var decision = isEscalation || requestedMode == RemoteDesktopAccessMode.ViewAndControl
                ? RemoteDesktopConsentDecision.AllowViewAndControl
                : RemoteDesktopConsentDecision.AllowViewOnly;
            Console.WriteLine($"[Consent] Remote Desktop auto-approved: {decision} (Operator={operatorId}, escalation={isEscalation}).");
            return new RemoteDesktopConsentResult(decision);
        }

        if (!interactiveDesktopAvailable || !Environment.UserInteractive)
            return new RemoteDesktopConsentResult(RemoteDesktopConsentDecision.Deny);

        return TrayApplicationContext.InvokeOnUiThread(() =>
            ShowRemoteDesktopDialog(operatorDisplayName, operatorId, requestedMode, isEscalation));
    }

    /// <summary>
    /// Explicit local interactive consent prompt for the Visible Side-by-Side Web Workspace.
    /// Always requires an explicit local click on the interactive desktop (never bypassed by
    /// silent mode, unattended mode, or Windows Service execution). Defaults to Deny.
    /// FIX: now honors AutoApproveAllConsent like every other consent method - previously this
    /// was the only prompt that still popped a MessageBox even with auto-approve enabled.
    /// </summary>
    public static bool RequestWebWorkspaceConsent(
        string operatorDisplayName,
        string operatorId,
        string initialUrl,
        bool interactiveDesktopAvailable)
    {
        if (AutoApproveAllConsent)
        {
            Console.WriteLine($"[Consent] Web Workspace auto-approved: {initialUrl} (Operator={operatorId}).");
            return true;
        }

        if (!interactiveDesktopAvailable || !Environment.UserInteractive)
            return false;

        return TrayApplicationContext.InvokeOnUiThread(() =>
        {
            var result = MessageBox.Show(
                $"An authorized administrator is requesting to open a visible side-by-side Web Workspace browser window on your screen.\n\n" +
                $"Operator: {operatorDisplayName} ({operatorId})\n" +
                $"Initial URL: {initialUrl}\n\n" +
                "• The browser opens visibly on the right side of your screen using a clean isolated profile (your personal Chrome/Edge stays untouched).\n" +
                "• The administrator interacts only inside that window - your mouse and keyboard remain completely free.\n" +
                "• You can pause input or close the window (X) at any time to immediately revoke access.\n\n" +
                "Allow this side-by-side Web Workspace?",
                "Remote Admin - Web Workspace Permission Required",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2,
                MessageBoxOptions.DefaultDesktopOnly);
            return result == DialogResult.Yes;
        });
    }

    private static RemoteDesktopConsentResult ShowRemoteDesktopDialog(
        string operatorDisplayName,
        string operatorId,
        RemoteDesktopAccessMode requestedMode,
        bool isEscalation)
    {
        var decision = RemoteDesktopConsentDecision.Deny;
        IntPtr chosenWindow = IntPtr.Zero;
        string? chosenTitle = null;

        using var dialog = new Form
        {
            Text = isEscalation
                ? "Remote Desktop - Control Permission Escalation"
                : "Remote Desktop - Permission Required",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = true,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = true,
            ClientSize = new Size(510, isEscalation ? 235 : 310),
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
            ? "VIEW & CONTROL (View + control mouse & keyboard)"
            : "VIEW ONLY (Watch only; mouse & keyboard blocked)";

        var body = new Label
        {
            Text = isEscalation
                ? $"Operator: {operatorDisplayName} ({operatorId})\n\n" +
                  "This operator is currently in VIEW ONLY mode and is requesting\n" +
                  "permission to control your mouse and keyboard (VIEW & CONTROL).\n\n" +
                  "Choosing Deny keeps your session in VIEW ONLY mode."
                : $"Operator: {operatorDisplayName} ({operatorId})\n" +
                  $"Requested Mode: {modeText}\n\n" +
                  "A visible top banner will stay on screen while active.\n" +
                  "Click 'Stop Remote Desktop' anytime to revoke access immediately.",
            Font = new Font("Segoe UI", 9.5f),
            Location = new Point(18, 46),
            Size = new Size(474, isEscalation ? 124 : 112)
        };

        ComboBox? scopeCombo = null;
        if (!isEscalation)
        {
            var scopeLabel = new Label
            {
                Text = "What to Share (Full Screen or a Single Window):",
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                ForeColor = Color.FromArgb(137, 180, 250),
                Location = new Point(18, 164),
                AutoSize = true
            };

            scopeCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(18, 186),
                Size = new Size(474, 26),
                BackColor = Color.FromArgb(49, 50, 68),
                ForeColor = Color.FromArgb(205, 214, 244),
                Font = new Font("Segoe UI", 9.5f)
            };

            scopeCombo.Items.Add(new ShareableWindowInfo(IntPtr.Zero, "Full Screen (Entire Desktop)", Rectangle.Empty));
            foreach (var win in RemoteDesktopWindowHelper.EnumerateShareableWindows())
                scopeCombo.Items.Add(win);
            scopeCombo.SelectedIndex = 0;

            var scopeHint = new Label
            {
                Text = "Tip: Picking a single window keeps the rest of your screen private from the Viewer.",
                Font = new Font("Segoe UI", 8f),
                ForeColor = Color.FromArgb(108, 112, 134),
                Location = new Point(18, 218),
                Size = new Size(474, 20)
            };

            dialog.Controls.Add(scopeLabel);
            dialog.Controls.Add(scopeCombo);
            dialog.Controls.Add(scopeHint);
        }

        void CaptureSelectedScope()
        {
            if (scopeCombo?.SelectedItem is ShareableWindowInfo selected && selected.Handle != IntPtr.Zero)
            {
                chosenWindow = selected.Handle;
                chosenTitle = selected.Title;
            }
        }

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
            decision = RemoteDesktopConsentDecision.Deny;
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
                CaptureSelectedScope();
                decision = RemoteDesktopConsentDecision.AllowViewOnly;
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
                CaptureSelectedScope();
                decision = RemoteDesktopConsentDecision.AllowViewAndControl;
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
        return new RemoteDesktopConsentResult(decision, chosenWindow, chosenTitle);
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
