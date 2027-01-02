// AuxWorkspaceBench/MainForm.cs
using AuxWorkspaceCore;

namespace AuxWorkspaceBench;

/// <summary>
/// Standalone debug harness: hosts the aux workspace engine AND the viewer
/// in one process. No sockets, no relay, no RMM - press F5 and test the
/// entire isolated-desktop / capture / input / profile-snapshot loop.
/// </summary>
public sealed class MainForm : Form
{
 private readonly ComboBox _cboBrowser = new()
 {
 DropDownStyle = ComboBoxStyle.DropDownList,
 Width = 110,
 Left = 10,
 Top = 12
 };

 private readonly Button _btnClone = new()
 {
 Text = "1) Snapshot profile",
 Width = 140,
 Left = 130,
 Top = 10
 };

 private readonly Button _btnStart = new()
 {
 Text = "2) Start",
 Width = 90,
 Left = 280,
 Top = 10
 };

 private readonly TextBox _txtLaunch = new()
 {
 Text = "notepad.exe",
 Width = 300,
 Left = 380,
 Top = 12
 };

 private readonly Button _btnLaunch = new()
 {
 Text = "Launch app",
 Width = 90,
 Left = 685,
 Top = 10
 };

 private readonly Button _btnLaunchBrowser = new()
 {
 Text = "Launch browser",
 Width = 110,
 Left = 780,
 Top = 10
 };

 private readonly Button _btnPeek = new()
 {
 Text = "Peek desktop",
 Width = 100,
 Left = 895,
 Top = 10
 };

 private readonly Button _btnStop = new()
 {
 Text = "Stop",
 Width = 70,
 Left = 1000,
 Top = 10
 };

 private readonly ComboBox _cboWindows = new()
 {
 DropDownStyle = ComboBoxStyle.DropDownList,
 Width = 380,
 Left = 10,
 Top = 45
 };

 private readonly CheckBox _chkStream = new()
 {
 Text = "Stream frames",
 Checked = true,
 Left = 400,
 Top = 47,
 AutoSize = true
 };

 private readonly Label _status = new()
 {
 Left = 520,
 Top = 47,
 Width = 580,
 AutoSize = true,
 ForeColor = Color.DimGray
 };

 private readonly PictureBox _pic = new()
 {
 Left = 10,
 Top = 75,
 Width = 1100,
 Height = 560,
 BorderStyle = BorderStyle.FixedSingle,
 SizeMode = PictureBoxSizeMode.Zoom,
 BackColor = Color.FromArgb(24, 24, 24),
 TabStop = true
 };

 private readonly TextBox _log = new()
 {
 Left = 10,
 Top = 645,
 Width = 1100,
 Height = 120,
 Multiline = true,
 ReadOnly = true,
 ScrollBars = ScrollBars.Vertical,
 Font = new Font("Consolas", 9f)
 };

 private AuxWorkspaceEngine? _engine;
 private bool _peeking;

 public MainForm()
 {
 Text = "Aux Workspace Test Bench";
 Width = 1140;
 Height = 820;
 KeyPreview = true;

 _cboBrowser.Items.AddRange(new object[] { "Chrome", "Brave", "Edge" });
 _cboBrowser.SelectedIndex = 0;

 Controls.AddRange(new Control[]
 {
 _cboBrowser, _btnClone, _btnStart, _txtLaunch, _btnLaunch,
 _btnLaunchBrowser, _btnPeek, _btnStop,
 _cboWindows, _chkStream, _status, _pic, _log
 });

 _btnClone.Click += BtnClone_Click;
 _btnStart.Click += BtnStart_Click;
 _btnLaunch.Click += BtnLaunch_Click;
 _btnLaunchBrowser.Click += BtnLaunchBrowser_Click;
 _btnPeek.Click += BtnPeek_Click;
 _btnStop.Click += BtnStop_Click;
 _cboWindows.SelectedIndexChanged += CboWindows_SelectedIndexChanged;

 _pic.MouseMove += Pic_MouseMove;
 _pic.MouseDown += Pic_MouseDown;
 _pic.MouseUp += Pic_MouseUp;
 _pic.MouseWheel += Pic_MouseWheel;
 KeyDown += Form_KeyDown;

 FormClosing += (_, _) => _engine?.Stop();
 }

 // ------------------------------------------------------------- actions

 private void BtnClone_Click(object? sender, EventArgs e)
 {
 var b = (BrowserKind)_cboBrowser.SelectedIndex;
 try
 {
 if (ProfileSnapshot.IsRunning(b))
 LogLine($"closing {b} so SQLite files unlock...");
 ProfileSnapshot.CloseBrowser(b);

 (int files, long bytes, int failed) = ProfileSnapshot.Create(b, fresh: false);
 if (files == 0 && failed == 0)
 {
 LogLine($"[{b}] existing snapshot reused: {ProfileSnapshot.DefaultDest(b)}");
 }
 else
 {
 double mb = bytes / (1024.0 * 1024.0);
 LogLine($"[{b}] snapshot: {files} files ({mb:F1} MB), {failed} failed");
 }
 LogLine($"[{b}] launch cmd: {ProfileSnapshot.BuildLaunchCommand(b)}");
 }
 catch (Exception ex)
 {
 LogLine("snapshot error: " + ex.Message);
 }
 }

 private void BtnStart_Click(object? sender, EventArgs e)
 {
 if (_engine is { IsRunning: true })
 {
 LogLine("engine already running");
 return;
 }

 _engine = new AuxWorkspaceEngine();
 _engine.Log += s => BeginInvoke(() => LogLine(s));
 _engine.FrameReady += Engine_FrameReady;
 _engine.WindowListChanged += Engine_WindowListChanged;

 try
 {
 _engine.Start();
 LogLine("aux workspace engine started - isolated desktop live.");
 }
 catch (Exception ex)
 {
 LogLine("start error: " + ex.Message);
 }
 }

 private void BtnLaunch_Click(object? sender, EventArgs e)
 {
 if (_engine is not { IsRunning: true })
 {
 LogLine("start the engine first");
 return;
 }
 try
 {
 int pid = _engine.Launch(_txtLaunch.Text.Trim());
 LogLine($"launched pid {pid} into aux desktop");
 }
 catch (Exception ex)
 {
 LogLine("launch error: " + ex.Message);
 }
 }

 private void BtnLaunchBrowser_Click(object? sender, EventArgs e)
 {
 if (_engine is not { IsRunning: true })
 {
 LogLine("start the engine first");
 return;
 }
 var b = (BrowserKind)_cboBrowser.SelectedIndex;
 string cmd = ProfileSnapshot.BuildLaunchCommand(b, "https://mail.google.com");
 try
 {
 int pid = _engine.Launch(cmd);
 LogLine($"browser pid {pid} on SNAPSHOT profile - Gmail should open logged in");
 }
 catch (Exception ex)
 {
 LogLine("browser launch error: " + ex.Message);
 }
 }

 private void BtnPeek_Click(object? sender, EventArgs e)
 {
 if (_engine is not { IsRunning: true })
 return;
 _peeking = !_peeking;
 _engine.Peek(_peeking);
 _btnPeek.Text = _peeking ? "Back to real" : "Peek desktop";
 if (_peeking)
 LogLine("PEEK: aux desktop is now on your monitor and receives your input.");
 else
 LogLine("back to normal desktop.");
 }

 private void BtnStop_Click(object? sender, EventArgs e)
 {
 _engine?.Stop();
 if (_pic.Image != null)
 {
 _pic.Image.Dispose();
 _pic.Image = null;
 }
 _cboWindows.Items.Clear();
 LogLine("stopped.");
 }

 // ------------------------------------------------------------- events

 private void Engine_FrameReady(AuxWorkspaceFrame frame)
 {
 if (!_chkStream.Checked || frame.Hwnd != _engine?.SelectedWindow)
 return;

 BeginInvoke(() =>
 {
 try
 {
 using var ms = new MemoryStream(frame.Jpeg);
 var newBmp = Image.FromStream(ms);
 Image? old = _pic.Image;
 _pic.Image = newBmp;
 old?.Dispose();
 _status.Text = $"{frame.Width}x{frame.Height} hwnd=0x{frame.Hwnd.ToInt64():X} {frame.Jpeg.Length / 1024.0:F0} KB";
 }
 catch (Exception ex)
 {
 LogLine("frame decode: " + ex.Message);
 }
 });
 }

 private void Engine_WindowListChanged(IReadOnlyList<WindowInfo> windows)
 {
 BeginInvoke(() =>
 {
 IntPtr keep = _engine?.SelectedWindow ?? IntPtr.Zero;
 _cboWindows.Items.Clear();
 foreach (WindowInfo w in windows)
 _ = _cboWindows.Items.Add(new ComboWin(w));
 foreach (object item in _cboWindows.Items)
 {
 if (((ComboWin)item).Info.Hwnd == keep)
 {
 _cboWindows.SelectedItem = item;
 break;
 }
 }
 });
 }

 private void CboWindows_SelectedIndexChanged(object? sender, EventArgs e)
 {
 if (_cboWindows.SelectedItem is ComboWin cw)
 _engine?.SelectWindow(cw.Info.Hwnd);
 }

 // ---------------------------------------------------- input forwarding

 // The viewer sees the window bitmap; map click coords from the zoomed
 // PictureBox back to image coords, then the engine converts to client
 // coords for PostMessage. The user's real cursor never moves.

 private (int x, int y) MapToImage(int mx, int my)
 {
 if (_pic.Image == null)
 return (-1, -1);

 float iw = _pic.Image.Width;
 float ih = _pic.Image.Height;
 float cw = _pic.ClientSize.Width;
 float ch = _pic.ClientSize.Height;
 float scale = Math.Min(cw / iw, ch / ih);
 float ox = (cw - iw * scale) / 2f;
 float oy = (ch - ih * scale) / 2f;

 return ((int)((mx - ox) / scale), (int)((my - oy) / scale));
 }

 private bool CanSendInput => _engine is { IsRunning: true } && _engine.SelectedWindow != IntPtr.Zero;

 private void Pic_MouseMove(object? sender, MouseEventArgs e)
 {
 if (!CanSendInput) return;
 (int x, int y) = MapToImage(e.X, e.Y);
 if (x >= 0) _engine!.ApplyMouse(_engine.SelectedWindow, "move", x, y);
 }

 private void Pic_MouseDown(object? sender, MouseEventArgs e)
 {
 if (!CanSendInput) return;
 (int x, int y) = MapToImage(e.X, e.Y);
 if (x < 0) return;
 string action = e.Button == MouseButtons.Right ? "rdown" : "down";
 _engine!.ApplyMouse(_engine.SelectedWindow, action, x, y);
 }

 private void Pic_MouseUp(object? sender, MouseEventArgs e)
 {
 if (!CanSendInput) return;
 (int x, int y) = MapToImage(e.X, e.Y);
 if (x < 0) return;
 string action = e.Button == MouseButtons.Right ? "rup" : "up";
 _engine!.ApplyMouse(_engine.SelectedWindow, action, x, y);
 }

 private void Pic_MouseWheel(object? sender, MouseEventArgs e)
 {
 if (!CanSendInput) return;
 (int x, int y) = MapToImage(e.X, e.Y);
 if (x < 0) return;
 _engine!.ApplyMouse(_engine.SelectedWindow, "wheel", x, y, e.Delta);
 }

 private void Form_KeyDown(object? sender, KeyEventArgs e)
 {
 if (!CanSendInput || ActiveControl != _pic) return;

 // Keys enum values == Win32 VK codes for the base key.
 int vk = (int)(e.KeyCode & Keys.KeyCode);
 _engine!.ApplyKey(_engine.SelectedWindow, vk, up: false);
 _engine.ApplyKey(_engine.SelectedWindow, vk, up: true);

 if (e.KeyCode == Keys.Enter) _engine.ApplyChar(_engine.SelectedWindow, '\r');
 if (e.KeyCode == Keys.Back) _engine.ApplyChar(_engine.SelectedWindow, '\b');
 if (e.KeyCode == Keys.Tab) _engine.ApplyChar(_engine.SelectedWindow, '\t');

 e.Handled = true;
 }

 // ------------------------------------------------------------ helpers

 private void LogLine(string s)
 {
 _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {s}{Environment.NewLine}");
 }

 private sealed class ComboWin
 {
 public WindowInfo Info { get; }
 public ComboWin(WindowInfo info) => Info = info;
 public override string ToString() => $"{Info.Title} ({Info.Width}x{Info.Height})";
 }
}