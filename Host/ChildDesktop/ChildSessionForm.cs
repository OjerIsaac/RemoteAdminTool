using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RemoteAdminTool.Host.ChildDesktop;

/// <summary>
/// Lightweight WinForms AxHost wrapper around Windows' built-in MsRdpClient10/11/12 ActiveX control
/// (C:\Windows\System32\mstscax.dll). Zero external COM PIA or NuGet dependencies.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class MsRdpClientAxHost : AxHost
{
    private ConnectionPointCookie? _cookie;
    private MsTscAxEventSink? _sink;

    public string SinkStatus { get; private set; } = "NotCreated";

    public event EventHandler? Connected;
    public event EventHandler? LoginCompleted;
    public event EventHandler<int>? Disconnected;
    public event EventHandler<int>? FatalError;
    public event EventHandler<int>? LogonError;

    public MsRdpClientAxHost(string clsid) : base(clsid)
    {
    }

    public object? GetRdpOcx() => GetOcx();

    protected override void CreateSink()
    {
        try
        {
            var ocx = GetOcx();
            if (ocx is not null)
            {
                _sink = new MsTscAxEventSink(this);
                _cookie = new ConnectionPointCookie(ocx, _sink, typeof(IMsTscAxEvents));
                SinkStatus = "OK";
            }
            else
            {
                SinkStatus = "OcxNull";
            }
        }
        catch (Exception ex)
        {
            SinkStatus = $"ERR:{ex.GetType().Name}:{ex.Message}";
            Console.WriteLine($"[ChildDesktop] IMsTscAxEvents sink attach warning: {ex.Message}");
        }
    }

    protected override void DetachSink()
    {
        try { _cookie?.Disconnect(); } catch { }
        _cookie = null;
        _sink = null;
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class MsTscAxEventSink : IMsTscAxEvents
    {
        private readonly MsRdpClientAxHost _owner;

        public MsTscAxEventSink(MsRdpClientAxHost owner) => _owner = owner;

        public void OnConnecting() { }
        public void OnConnected() => _owner.Connected?.Invoke(_owner, EventArgs.Empty);
        public void OnLoginComplete() => _owner.LoginCompleted?.Invoke(_owner, EventArgs.Empty);
        public void OnDisconnected(int discReason) => _owner.Disconnected?.Invoke(_owner, discReason);
        public void OnFatalError(int errorCode) => _owner.FatalError?.Invoke(_owner, errorCode);
        public void OnLogonError(int lError) => _owner.LogonError?.Invoke(_owner, lError);
    }
}

/// <summary>
/// Visible side-by-side Host window hosting the official Windows Child Session (MsRdpClient).
/// Positioned on the right half of the primary desktop with a prominent top control bar showing
/// the authenticated remote operator, Pause Input toggle, and Stop &amp; Close revocation button.
/// Closing this window immediately disconnects and logs off the Child Session.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal sealed class ChildSessionForm : Form
{
    private readonly MsRdpClientAxHost _rdpHost;
    private readonly Label _statusLabel;
    private readonly Button _pauseButton;
    private readonly Button _stopButton;
    private readonly string _operatorDisplayName;
    private readonly int _targetWidth;
    private readonly int _targetHeight;
    private bool _allowProgrammaticClose;
    private bool _inputEnabled = true;
    private bool _connectAttempted;
    private bool _enableCredSsp = true;
    private bool _retriedWithoutCredSsp;
    private bool _loginCompleted;
    private int? _lastLogonError;
    private int? _lastDisconnectCode;

    public event EventHandler? StopRequested;
    public event EventHandler? ToggleInputRequested;
    public event EventHandler? LoginCompleted;
    public event EventHandler<string>? ConnectionError;

    public ChildSessionForm(string rdpClsid, string operatorDisplayName, int targetWidth, int targetHeight)
    {
        _operatorDisplayName = string.IsNullOrWhiteSpace(operatorDisplayName) ? "Authorized Admin" : operatorDisplayName;
        _targetWidth = Math.Clamp(targetWidth, 640, 1920);
        _targetHeight = Math.Clamp(targetHeight, 480, 1200);

        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        int winW = Math.Clamp(area.Width / 2, 640, area.Width - 16);
        int winH = Math.Clamp(area.Height - 16, 520, area.Height - 16);
        int winX = Math.Max(area.Left, area.Right - winW - 4);
        int winY = area.Top + 8;

        Text = $"Remote Child Desktop - {operatorDisplayName} (Close X to End)";
        StartPosition = FormStartPosition.Manual;
        Location = new Point(winX, winY);
        Size = new Size(winW, winH);
        MinimumSize = new Size(640, 480);
        BackColor = Color.FromArgb(17, 17, 27);
        ShowInTaskbar = true;

        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 42,
            BackColor = Color.FromArgb(24, 46, 42),
            Padding = new Padding(10, 5, 10, 5)
        };

        var barLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent
        };
        barLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        barLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        barLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(166, 227, 161),
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            AutoEllipsis = true,
            Text = $"● CHILD DESKTOP (CONNECTING) · {operatorDisplayName}"
        };

        _pauseButton = new Button
        {
            Text = "Pause Input",
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(249, 226, 175),
            ForeColor = Color.FromArgb(30, 30, 46),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Padding = new Padding(8, 2, 8, 2),
            Cursor = Cursors.Hand,
            Margin = new Padding(8, 0, 0, 0)
        };
        _pauseButton.FlatAppearance.BorderSize = 0;
        _pauseButton.Click += (_, _) => ToggleInputRequested?.Invoke(this, EventArgs.Empty);

        _stopButton = new Button
        {
            Text = "Stop & Close",
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(243, 139, 168),
            ForeColor = Color.FromArgb(30, 30, 46),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Padding = new Padding(8, 2, 8, 2),
            Cursor = Cursors.Hand,
            Margin = new Padding(8, 0, 0, 0)
        };
        _stopButton.FlatAppearance.BorderSize = 0;
        _stopButton.Click += (_, _) => StopRequested?.Invoke(this, EventArgs.Empty);

        barLayout.Controls.Add(_statusLabel, 0, 0);
        barLayout.Controls.Add(_pauseButton, 1, 0);
        barLayout.Controls.Add(_stopButton, 2, 0);
        topBar.Controls.Add(barLayout);

        _rdpHost = new MsRdpClientAxHost(rdpClsid)
        {
            Dock = DockStyle.Fill
        };
        _rdpHost.Connected += OnRdpConnected;
        _rdpHost.LoginCompleted += OnRdpLoginCompleted;
        _rdpHost.Disconnected += OnRdpDisconnected;
        _rdpHost.FatalError += OnRdpFatalError;
        _rdpHost.LogonError += OnRdpLogonError;

        ((System.ComponentModel.ISupportInitialize)_rdpHost).BeginInit();
        Controls.Add(_rdpHost);
        Controls.Add(topBar);
        ((System.ComponentModel.ISupportInitialize)_rdpHost).EndInit();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (!_connectAttempted)
        {
            _connectAttempted = true;
            ConnectChildSession();
        }
    }

    public void UpdateHeader(string operatorDisplayName, int childSessionId, bool inputEnabled)
    {
        _inputEnabled = inputEnabled;
        var op = string.IsNullOrWhiteSpace(operatorDisplayName) ? "Authorized Admin" : operatorDisplayName;
        var sidText = childSessionId > 0 ? $"Session #{childSessionId}" : "Connecting...";

        if (_inputEnabled)
        {
            _statusLabel.Parent!.Parent!.BackColor = Color.FromArgb(24, 46, 42);
            _statusLabel.ForeColor = Color.FromArgb(166, 227, 161);
            _statusLabel.Text = $"● CHILD DESKTOP (LIVE) · {op} · {sidText}";
            _pauseButton.Text = "Pause Input";
            _pauseButton.BackColor = Color.FromArgb(249, 226, 175);
        }
        else
        {
            _statusLabel.Parent!.Parent!.BackColor = Color.FromArgb(24, 38, 58);
            _statusLabel.ForeColor = Color.FromArgb(137, 180, 250);
            _statusLabel.Text = $"● CHILD DESKTOP (INPUT PAUSED) · {op} · {sidText}";
            _pauseButton.Text = "Resume Input";
            _pauseButton.BackColor = Color.FromArgb(166, 227, 161);
        }
    }

    public void CloseProgrammatically()
    {
        _allowProgrammaticClose = true;
        DisconnectRdpSafely();
        try
        {
            if (!IsDisposed)
                Close();
        }
        catch { }
    }

    private void ConnectChildSession()
    {
        string step = "Init";
        try
        {
            var ocx = _rdpHost.GetRdpOcx();
            if (ocx is null)
            {
                ConnectionError?.Invoke(this, "Could not initialize Microsoft RDP ActiveX control.");
                return;
            }

            // 1. Enable Child Session mode FIRST via verified IMsRdpExtendedSettings COM interface
            step = "SetConnectToChildSession";
            if (ocx is IMsRdpExtendedSettings extSettings)
            {
                object enableChild = true;
                extSettings.put_Property("ConnectToChildSession", ref enableChild);
            }
            else
            {
                ConnectionError?.Invoke(this, "Installed MsRdpClient does not expose IMsRdpExtendedSettings.");
                return;
            }

            // 2. Bind to local loopback and current Windows user
            step = "SetServer";
            SetComProp(ocx, "Server", "localhost");
            TrySetComProp(ocx, "UserName", Environment.UserName);

            step = "SetDesktopSize";
            TrySetComProp(ocx, "DesktopWidth", _targetWidth);
            TrySetComProp(ocx, "DesktopHeight", _targetHeight);
            TrySetComProp(ocx, "ColorDepth", 32);

            // 3. Configure loopback Child Session advanced settings
            step = "SetAdvancedSettings";
            var adv = GetComProp(ocx, "AdvancedSettings9")
                   ?? GetComProp(ocx, "AdvancedSettings7")
                   ?? GetComProp(ocx, "AdvancedSettings2");
            if (adv is not null)
            {
                TrySetComProp(adv, "EnableCredSspSupport", _enableCredSsp);
                TrySetComProp(adv, "AuthenticationLevel", 0);
                TrySetComProp(adv, "SmartSizing", true);
                TrySetComProp(adv, "RedirectClipboard", false);
                TrySetComProp(adv, "RedirectDrives", false);
                TrySetComProp(adv, "RedirectPrinters", false);
                TrySetComProp(adv, "AudioRedirectionMode", 2); // Do not play duplicate audio on Host
                TrySetComProp(adv, "DisplayConnectionBar", false);
            }

            step = "Connect";
            InvokeComMethod(ocx, "Connect");
        }
        catch (Exception ex)
        {
            var msg = ex.InnerException?.Message ?? ex.Message;
            ConnectionError?.Invoke(this, $"Child Session ActiveX [{step}] failed: {msg}");
        }
    }

    private void OnRdpConnected(object? sender, EventArgs e)
    {
        if (IsDisposed || _allowProgrammaticClose) return;
        _statusLabel.Text = $"● CHILD DESKTOP (SIGNING IN) · {_operatorDisplayName}";
    }

    private void OnRdpLoginCompleted(object? sender, EventArgs e)
    {
        if (IsDisposed || _allowProgrammaticClose) return;
        _loginCompleted = true;
        LoginCompleted?.Invoke(this, EventArgs.Empty);
    }

    private void OnRdpLogonError(object? sender, int lError)
    {
        _lastLogonError = lError;
        Console.WriteLine($"[ChildDesktop] RDP OnLogonError event: {lError}");
    }

    private void OnRdpFatalError(object? sender, int errorCode)
    {
        if (IsDisposed || _allowProgrammaticClose) return;
        ConnectionError?.Invoke(this, $"Windows Child Session fatal RDP error (code {errorCode}).");
    }

    private void OnRdpDisconnected(object? sender, int discReason)
    {
        _lastDisconnectCode = discReason;
        if (IsDisposed || _allowProgrammaticClose) return;

        if (_loginCompleted)
        {
            StopRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Automatic one-time fallback for non-NLA / CredSSP mismatch setups
        if (!_retriedWithoutCredSsp && discReason is 2825 or 2055 or 3080 or 2308 or 516)
        {
            _retriedWithoutCredSsp = true;
            _enableCredSsp = false;
            _statusLabel.Text = $"● CHILD DESKTOP (RETRYING AUTH) · {_operatorDisplayName}";
            Console.WriteLine($"[ChildDesktop] RDP disconnected (code {discReason}) with CredSSP=true; retrying once with CredSSP=false...");
            BeginInvoke(new Action(ConnectChildSession));
            return;
        }

        var desc = GetRdpErrorDescription(discReason);
        var logonNote = _lastLogonError.HasValue ? $" [logon code {_lastLogonError.Value}]" : "";
        var hint = discReason is 2055 or 2825 or 516 or 2308 or 3847
            ? " Ensure this Windows account has a password set, and if Child Sessions were just enabled for the first time, sign out and sign back into Windows once."
            : "";

        ConnectionError?.Invoke(this, $"Windows Child Session disconnected (code {discReason}{logonNote}): {desc}{hint}");
    }

    public string GetConnectionDiagnostics()
    {
        try
        {
            var ocx = _rdpHost.GetRdpOcx();
            var conn = ocx is not null ? GetComProp(ocx, "Connected")?.ToString() ?? "null" : "ocx-null";
            var ext = ocx is not null ? GetComProp(ocx, "ExtendedDisconnectReason")?.ToString() ?? "null" : "ocx-null";
            string childProp = "n/a";
            if (ocx is IMsRdpExtendedSettings extSettings)
            {
                try
                {
                    extSettings.get_Property("ConnectToChildSession", out var val);
                    childProp = val?.ToString() ?? "null";
                }
                catch (Exception ex)
                {
                    childProp = $"err:{ex.HResult:X8}";
                }
            }

            bool wtsOk = ChildSessionInterop.WTSIsChildSessionsEnabled(out bool wtsEnabled);
            string desc = _lastDisconnectCode.HasValue ? GetRdpErrorDescription(_lastDisconnectCode.Value) : "";
            return $"Conn={conn}, ChildProp={childProp}, WtsEn={wtsOk}/{wtsEnabled}, Ext={ext}, Sink={_rdpHost.SinkStatus}, Disc={_lastDisconnectCode?.ToString() ?? "none"}, Logon={_lastLogonError?.ToString() ?? "none"}{(string.IsNullOrEmpty(desc) ? "" : $", Desc={desc}")}";
        }
        catch (Exception ex)
        {
            return $"DiagErr={ex.Message}, Sink={_rdpHost.SinkStatus}";
        }
    }

    private string GetRdpErrorDescription(int discReason)
    {
        try
        {
            var ocx = _rdpHost.GetRdpOcx();
            if (ocx is not null)
            {
                int extReason = 0;
                var extObj = GetComProp(ocx, "ExtendedDisconnectReason");
                if (extObj is int i) extReason = i;
                else if (extObj is short s) extReason = s;

                var descObj = ocx.GetType().InvokeMember(
                    "GetErrorDescription",
                    BindingFlags.InvokeMethod,
                    null,
                    ocx,
                    [discReason, extReason]);

                if (descObj is string desc && !string.IsNullOrWhiteSpace(desc))
                    return desc.Trim();
            }
        }
        catch { }

        return $"RDP disconnect reason {discReason}.";
    }

    private void DisconnectRdpSafely()
    {
        try
        {
            var ocx = _rdpHost.GetRdpOcx();
            if (ocx is null) return;
            var connectedObj = GetComProp(ocx, "Connected");
            if (connectedObj is short s && s != 0)
                InvokeComMethod(ocx, "Disconnect");
            else if (connectedObj is int i && i != 0)
                InvokeComMethod(ocx, "Disconnect");
        }
        catch { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        DisconnectRdpSafely();
        if (e.CloseReason == CloseReason.UserClosing && !_allowProgrammaticClose)
        {
            e.Cancel = true;
            StopRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        base.OnFormClosing(e);
    }

    private static void SetComProp(object target, string name, object value) =>
        target.GetType().InvokeMember(name, BindingFlags.SetProperty, null, target, [value]);

    private static void TrySetComProp(object target, string name, object value)
    {
        try { SetComProp(target, name, value); } catch { }
    }

    private static object? GetComProp(object target, string name)
    {
        try { return target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null); }
        catch { return null; }
    }

    private static void InvokeComMethod(object target, string name) =>
        target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, null);
}
