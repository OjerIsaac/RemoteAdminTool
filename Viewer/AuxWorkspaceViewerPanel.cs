using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AuxWorkspace;
using AuxWorkspaceCore;
using UserControl = System.Windows.Controls.UserControl;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;
using CheckBox = System.Windows.Controls.CheckBox;
using Image = System.Windows.Controls.Image;
using Point = System.Windows.Point;

namespace Viewer;

/// <summary>
/// WPF viewer panel for the Auxiliary Workspace plugin. Renders frames from
/// the host's hidden desktop and forwards mouse/keyboard input back over the
/// relay. Host it inside a WPF TabItem (tabItem.Content = panel) and wire:
/// Send - transmits a plugin frame to the host
/// HandleHostMessage - call from the viewer receive dispatch for types 150-255
/// </summary>
public sealed class AuxWorkspaceViewerPanel : UserControl
{
 /// <summary>Set by the viewer app: transmits a plugin frame to the host.</summary>
  public Action<byte, byte[]>? Send { get; set; }

 private readonly ComboBox _cboWindows = new()
  {
  Width = 380,
 Margin = new Thickness(8, 8, 4, 0),
  VerticalAlignment = VerticalAlignment.Center
 };

 private readonly Button _btnStart = new()
  {
  Content = "Start",
 Width = 70,
 Margin = new Thickness(0, 8, 4, 0),
  VerticalAlignment = VerticalAlignment.Center
 };

 private readonly Button _btnStop = new()
  {
  Content = "Stop",
 Width = 60,
 Margin = new Thickness(0, 8, 4, 0),
  VerticalAlignment = VerticalAlignment.Center
 };

 private readonly Button _btnSnapshot = new()
  {
 Content = "Snapshot profile",
 Width = 120,
 Margin = new Thickness(0, 8, 4, 0),
  VerticalAlignment = VerticalAlignment.Center
 };

 private readonly Button _btnBrowser = new()
  {
  Content = "Launch browser",
 Width = 110,
 Margin = new Thickness(0, 8, 4, 0),
 VerticalAlignment = VerticalAlignment.Center
 };

 private readonly TextBox _txtLaunch = new()
  {
 Text = "notepad.exe",
 Width = 200,
 Margin = new Thickness(0, 8, 4, 0),
  VerticalAlignment = VerticalAlignment.Center,
 VerticalContentAlignment = VerticalAlignment.Center
 };

 private readonly Button _btnLaunch = new()
  {
 Content = "Launch app",
 Width = 90,
 Margin = new Thickness(0, 8, 4, 0),
  VerticalAlignment = VerticalAlignment.Center
 };

 private readonly CheckBox _chkStream = new()
  {
  Content = "Stream",
  IsChecked = true,
 Margin = new Thickness(0, 8, 4, 0),
  VerticalAlignment = VerticalAlignment.Center
 };

 private readonly ComboBox _cboBrowser = new()
  {
  Width = 90,
 Margin = new Thickness(0, 8, 4, 0),
 VerticalAlignment = VerticalAlignment.Center
 };

 private readonly TextBlock _status = new()
 {
 Margin = new Thickness(4, 0, 0, 0),
 VerticalAlignment = VerticalAlignment.Center,
 Foreground = Brushes.DimGray,
  TextTrimming = TextTrimming.CharacterEllipsis
 };

 private readonly Image _img = new()
  {
 Stretch = Stretch.Uniform,
 Margin = new Thickness(8),
  Focusable = true
 };

 private long _selectedHwnd;
 private int _lastMoveTick;

  public AuxWorkspaceViewerPanel()
 {
 _cboBrowser.Items.Add("Chrome");
  _cboBrowser.Items.Add("Brave");
 _cboBrowser.Items.Add("Edge");
 _cboBrowser.SelectedIndex = 0;

  var imgHost = new Border
  {
  BorderBrush = Brushes.Gray,
  BorderThickness = new Thickness(1),
  Background = new SolidColorBrush(Color.FromRgb(24, 24, 24)),
  Child = _img,
  Margin = new Thickness(8, 0, 8, 8)
 };

 var toolbar = new StackPanel { Orientation = Orientation.Horizontal };
 toolbar.Children.Add(_cboWindows);
 toolbar.Children.Add(_btnStart);
  toolbar.Children.Add(_btnStop);
 toolbar.Children.Add(_btnSnapshot);
 toolbar.Children.Add(_btnBrowser);
  toolbar.Children.Add(_txtLaunch);
 toolbar.Children.Add(_btnLaunch);
 toolbar.Children.Add(_chkStream);
  toolbar.Children.Add(_cboBrowser);
  toolbar.Children.Add(_status);

  var root = new DockPanel();
 DockPanel.SetDock(toolbar, Dock.Top);
 root.Children.Add(toolbar);
 root.Children.Add(imgHost);
  Content = root;

  _btnStart.Click += (_, _) => Send?.Invoke(AuxWsMsg.Start,
  AuxWsCodec.Encode(AuxWsMsg.Start, new AuxWsStartRequest(null)));

  _btnStop.Click += (_, _) =>
   Send?.Invoke(AuxWsMsg.Stop, AuxWsCodec.EncodeEmpty(AuxWsMsg.Stop));

 _btnSnapshot.Click += (_, _) => Send?.Invoke(AuxWsMsg.Snapshot,
  AuxWsCodec.Encode(AuxWsMsg.Snapshot,
  new AuxWsSnapshotRequest(_cboBrowser.SelectedIndex, Fresh: false)));

  _btnBrowser.Click += (_, _) =>
 {
  string cmd = ProfileSnapshot.BuildLaunchCommand(
  (BrowserKind)_cboBrowser.SelectedIndex, "https://mail.google.com");
  Send?.Invoke(AuxWsMsg.Launch,
  AuxWsCodec.Encode(AuxWsMsg.Launch, new AuxWsLaunchRequest(cmd)));
 };

 _btnLaunch.Click += (_, _) => Send?.Invoke(AuxWsMsg.Launch,
  AuxWsCodec.Encode(AuxWsMsg.Launch, new AuxWsLaunchRequest(_txtLaunch.Text.Trim())));

 _cboWindows.SelectionChanged += (_, _) =>
  {
 if (_cboWindows.SelectedItem is ComboWin cw)
 {
   _selectedHwnd = cw.Info.Hwnd;
   Send?.Invoke(AuxWsMsg.Select,
   AuxWsCodec.Encode(AuxWsMsg.Select, new AuxWsSelectRequest(cw.Info.Hwnd)));
 }
  };

 _img.PreviewMouseMove += Img_PreviewMouseMove;
 _img.PreviewMouseDown += Img_PreviewMouseDown;
  _img.PreviewMouseUp += Img_PreviewMouseUp;
  _img.MouseWheel += Img_MouseWheel;
 _img.PreviewKeyDown += Img_PreviewKeyDown;
 _img.PreviewKeyUp += Img_PreviewKeyUp;
  _img.TextInput += Img_TextInput;
 _img.MouseLeftButtonDown += (_, _) => _ = _img.Focus();
  }

 /// <summary>Call from the viewer's receive dispatch for frame types 150-255.</summary>
 public void HandleHostMessage(byte type, byte[] frame)
 {
 byte[] payload = AuxWsCodec.DecodePayload(frame);

 switch (type)
  {
  case AuxWsMsg.Frame:
 {
  if (_chkStream.IsChecked != true)
  return;
  var msg = AuxWsCodec.Decode<AuxWsFrameMessage>(payload);
  _ = Dispatcher.BeginInvoke(new Action(() => ShowFrame(msg)));
  break;
 }

 case AuxWsMsg.WindowList:
 {
  var list = AuxWsCodec.Decode<AuxWsWindowInfo[]>(payload);
  _ = Dispatcher.BeginInvoke(new Action(() => ShowWindows(list)));
  break;
 }

  case AuxWsMsg.Log:
 {
   var msg = AuxWsCodec.Decode<AuxWsLogMessage>(payload);
 _ = Dispatcher.BeginInvoke(new Action(() => _status.Text = msg.Text));
  break;
   }
 }
 }

 // ------------------------------------------------------------ rendering

  private void ShowFrame(AuxWsFrameMessage msg)
 {
  try
 {
 var bmp = new BitmapImage();
  using var ms = new MemoryStream(msg.Jpeg);
  bmp.BeginInit();
  bmp.CacheOption = BitmapCacheOption.OnLoad;
  bmp.StreamSource = ms;
 bmp.EndInit();
  bmp.Freeze();
  _img.Source = bmp;
  _status.Text = $"{msg.Width}x{msg.Height} {msg.Jpeg.Length / 1024.0:F0} KB";
  }
  catch (Exception ex)
 {
  _status.Text = "frame decode: " + ex.Message;
 }
  }

 private void ShowWindows(AuxWsWindowInfo[] list)
  {
 long keep = _selectedHwnd;
  _cboWindows.Items.Clear();
 foreach (AuxWsWindowInfo w in list)
  {
 _ = _cboWindows.Items.Add(new ComboWin(w));
 }
  foreach (object item in _cboWindows.Items)
  {
  if (((ComboWin)item).Info.Hwnd == keep)
  {
  _cboWindows.SelectedItem = item;
  break;
  }
  }
 }

 // ----------------------------------------------------------- input path

 private bool CanSend => Send != null && _selectedHwnd != 0;

  private void SendInput(string kind, int x = 0, int y = 0, int delta = 0,
  int vk = 0, bool up = false, string? text = null)
  {
  var req = new AuxWsInputRequest(kind, _selectedHwnd, x, y, delta, vk, up, text);
  Send?.Invoke(AuxWsMsg.Input, AuxWsCodec.Encode(AuxWsMsg.Input, req));
 }

  private Point MapToImage(Point p)
 {
  if (_img.Source is not BitmapSource src || _img.ActualWidth < 1 || _img.ActualHeight < 1)
  return new Point(-1, -1);

 double scale = Math.Min(
  _img.ActualWidth / src.PixelWidth,
  _img.ActualHeight / src.PixelHeight);
 double ox = (_img.ActualWidth - src.PixelWidth * scale) / 2.0;
  double oy = (_img.ActualHeight - src.PixelHeight * scale) / 2.0;

  return new Point((p.X - ox) / scale, (p.Y - oy) / scale);
 }

  private void Img_PreviewMouseMove(object sender, MouseEventArgs e)
 {
 if (!CanSend)
  return;

 // Throttle: cap at ~33 moves/sec so the relay is not flooded.
 int now = Environment.TickCount;
 if (now - _lastMoveTick < 30)
  return;
  _lastMoveTick = now;

  Point p = MapToImage(e.GetPosition(_img));
 if (p.X >= 0)
  SendInput("move", (int)p.X, (int)p.Y);
 }

  private void Img_PreviewMouseDown(object sender, MouseButtonEventArgs e)
  {
 if (!CanSend)
  return;
 Point p = MapToImage(e.GetPosition(_img));
  if (p.X < 0)
 return;
  SendInput(e.ChangedButton == MouseButton.Right ? "rdown" : "down", (int)p.X, (int)p.Y);
 }

  private void Img_PreviewMouseUp(object sender, MouseButtonEventArgs e)
 {
  if (!CanSend)
 return;
  Point p = MapToImage(e.GetPosition(_img));
 if (p.X < 0)
 return;
  SendInput(e.ChangedButton == MouseButton.Right ? "rup" : "up", (int)p.X, (int)p.Y);
 }

 private void Img_MouseWheel(object sender, MouseWheelEventArgs e)
  {
 if (!CanSend)
  return;
 Point p = MapToImage(e.GetPosition(_img));
  if (p.X < 0)
 return;
  SendInput("wheel", (int)p.X, (int)p.Y, delta: e.Delta);
  e.Handled = true;
  }

 private void Img_PreviewKeyDown(object sender, KeyEventArgs e)
 {
 if (!CanSend || !_img.IsFocused)
  return;

  Key key = e.Key == Key.System ? e.SystemKey : e.Key;
 int vk = KeyInterop.VirtualKeyFromKey(key);
  SendInput("key", vk: vk, up: false);

 if (key == Key.Enter)
   SendInput("char", text: "\r");
  else if (key == Key.Back)
  SendInput("char", text: "\b");
 else if (key == Key.Tab)
  SendInput("char", text: "\t");

  e.Handled = true;
 }

 private void Img_PreviewKeyUp(object sender, KeyEventArgs e)
 {
  if (!CanSend)
 return;
  Key key = e.Key == Key.System ? e.SystemKey : e.Key;
  SendInput("key", vk: KeyInterop.VirtualKeyFromKey(key), up: true);
  e.Handled = true;
  }

 private void Img_TextInput(object sender, TextCompositionEventArgs e)
 {
 if (!CanSend)
 return;
  foreach (char c in e.Text)
  SendInput("char", text: c.ToString());
  e.Handled = true;
 }

 private sealed class ComboWin
 {
 public AuxWsWindowInfo Info { get; }
  public ComboWin(AuxWsWindowInfo info) => Info = info;
 public override string ToString() => $"{Info.Title} ({Info.Width}x{Info.Height})";
  }
}