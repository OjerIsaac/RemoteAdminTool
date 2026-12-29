using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.RemoteDesktop;

/// <summary>
/// Abstraction over Win32 input injection so automated tests can verify exact mouse/keyboard
/// dispatch and held-input cleanup without mutating the developer's physical cursor or keyboard.
/// </summary>
public interface IRemoteDesktopInputSink
{
    void MoveMouse(int screenX, int screenY);
    void ClickMouse(MouseButtonKind button, MouseButtonAction action, int screenX, int screenY);
    void ScrollMouse(int deltaY);
    void SendKey(int virtualKeyCode, KeyAction action);
}

/// <summary>
/// Production input sink backed by the existing Win32 SendInput <see cref="InputInjector"/>.
/// </summary>
public sealed class Win32RemoteDesktopInputSink : IRemoteDesktopInputSink
{
    private readonly InputInjector _injector;

    public Win32RemoteDesktopInputSink(InputInjector injector)
    {
        _injector = injector ?? throw new ArgumentNullException(nameof(injector));
    }

    public void MoveMouse(int screenX, int screenY) => _injector.MoveMouse(screenX, screenY);

    public void ClickMouse(MouseButtonKind button, MouseButtonAction action, int screenX, int screenY) =>
        _injector.ClickMouse(button, action, screenX, screenY);

    public void ScrollMouse(int deltaY) => _injector.ScrollMouse(deltaY);

    public void SendKey(int virtualKeyCode, KeyAction action) => _injector.SendKey(virtualKeyCode, action);
}

/// <summary>
/// Applies authorized Remote Desktop mouse/keyboard input relative to the active monitor bounds
/// and tracks held buttons/keys so disconnection or revocation cleanly releases all input state.
/// </summary>
public sealed class RemoteDesktopInputController
{
    private readonly object _sync = new();
    private readonly IRemoteDesktopInputSink _sink;
    private readonly HashSet<MouseButtonKind> _heldButtons = new();
    private readonly HashSet<int> _heldKeys = new();

    private int _monitorOffsetX;
    private int _monitorOffsetY;
    private int _monitorWidth = 1920;
    private int _monitorHeight = 1080;
    private int _lastScreenX;
    private int _lastScreenY;

    public RemoteDesktopInputController(IRemoteDesktopInputSink sink)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
    }

    public int HeldKeyCount { get { lock (_sync) return _heldKeys.Count; } }
    public int HeldButtonCount { get { lock (_sync) return _heldButtons.Count; } }

    public void UpdateMonitorBounds(int offsetX, int offsetY, int width, int height)
    {
        lock (_sync)
        {
            _monitorOffsetX = offsetX;
            _monitorOffsetY = offsetY;
            _monitorWidth = Math.Max(1, width);
            _monitorHeight = Math.Max(1, height);
        }
    }

    public void Apply(RemoteDesktopInputMessage input)
    {
        lock (_sync)
        {
            switch (input.Kind)
            {
                case RemoteDesktopInputKind.MouseMove:
                {
                    var (sx, sy) = MapToScreenLocked(input.X, input.Y);
                    _lastScreenX = sx;
                    _lastScreenY = sy;
                    _sink.MoveMouse(sx, sy);
                    break;
                }

                case RemoteDesktopInputKind.MouseButton:
                {
                    var (sx, sy) = MapToScreenLocked(input.X, input.Y);
                    _lastScreenX = sx;
                    _lastScreenY = sy;
                    if (input.ButtonAction == MouseButtonAction.Down)
                        _heldButtons.Add(input.Button);
                    else
                        _heldButtons.Remove(input.Button);

                    _sink.ClickMouse(input.Button, input.ButtonAction, sx, sy);
                    break;
                }

                case RemoteDesktopInputKind.MouseWheel:
                    _sink.ScrollMouse(input.WheelDelta);
                    break;

                case RemoteDesktopInputKind.Key:
                    if (input.KeyAction == KeyAction.Down)
                        _heldKeys.Add(input.VirtualKeyCode);
                    else
                        _heldKeys.Remove(input.VirtualKeyCode);

                    _sink.SendKey(input.VirtualKeyCode, input.KeyAction);
                    break;
            }
        }
    }

    /// <summary>
    /// Releases every remotely pressed key and mouse button immediately.
    /// Must be called on disconnect, revocation, expiry, or network interruption.
    /// </summary>
    public void ReleaseAllHeldInputs()
    {
        lock (_sync)
        {
            foreach (var button in _heldButtons.ToArray())
            {
                try { _sink.ClickMouse(button, MouseButtonAction.Up, _lastScreenX, _lastScreenY); }
                catch { }
            }
            _heldButtons.Clear();

            foreach (var vk in _heldKeys.ToArray())
            {
                try { _sink.SendKey(vk, KeyAction.Up); }
                catch { }
            }
            _heldKeys.Clear();
        }
    }

    private (int ScreenX, int ScreenY) MapToScreenLocked(int x, int y)
    {
        int clampedX = Math.Clamp(x, 0, Math.Max(0, _monitorWidth - 1));
        int clampedY = Math.Clamp(y, 0, Math.Max(0, _monitorHeight - 1));
        return (_monitorOffsetX + clampedX, _monitorOffsetY + clampedY);
    }
}
