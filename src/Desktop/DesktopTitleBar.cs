using AwaConnect.UI;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Icons = AwA.Arc.ArcIcons;

namespace AwaConnect.Desktop;

internal sealed class DesktopTitleBar(DesktopClient client, NiriActivation? activation) : IDesktopTitleBar
{
    public string StyleSheet => """
    /* The controls share the page header. Keep them reachable above a modal,
       including at the very top-right pixel of a maximized window. */
    .custom-controls .topbar { padding-right:164px; }
    .window-controls { position:absolute; z-index:32; top:0; right:0; height:85px; gap:0; }
    .window-divider { width:1px; height:22px; margin-right:11px; background-color:var(--ac-edge); }
    .window-button,.window-face { display:flex; flex-direction:row; align-items:center; justify-content:center; flex-shrink:0; }
    .window-button { width:40px; height:100%; padding:0; border:none; border-radius:0;
        background-color:transparent; color:var(--ac-muted); cursor:default; }
    .window-button.close { width:52px; padding-right:12px; }
    .window-face { width:36px; height:34px; border-radius:9px;
        transition:background-color 120ms ease-out, color 120ms ease-out, transform 100ms ease-out; }
    .window-button:hover .window-face,.window-button:focus-visible .window-face { background-color:var(--ac-hover); color:var(--ac-ink); }
    .window-button:active .window-face { background-color:var(--ac-raised); transform:scale(.93); }
    .window-button.close:hover .window-face { background-color:#D93950; color:#FFFFFF; }
    .window-button.close:active .window-face { background-color:#B6253B; }
    .quiet .window-face { transition:none; }
    .quiet .window-button:active .window-face { transform:none; }
    .short .window-controls { height:60px; }
    .desktop.phone .topbar .mark { display:none; }
    .custom-controls.phone .topbar { padding-right:122px; gap:5px; }
    .phone .window-controls { height:68px; }
    .phone .window-button { width:34px; }
    .phone .window-button.close { width:40px; padding-right:6px; }
    .phone .window-face { width:32px; height:32px; }
    .phone .window-divider { margin-right:4px; }
    .modal-caption { position:absolute; z-index:31; top:0; left:0; right:0; height:64px; }
    .desktop .modal-veil { padding-top:64px; padding-bottom:64px; }
    .has-sheet .window-controls { height:64px; }
    .has-sheet .window-button { padding-top:21px; }
    .has-sheet .window-divider { margin-top:21px; }
    .phone.has-sheet .window-controls { height:50px; }
    .phone.has-sheet .window-button { padding-top:18px; }
    .phone.has-sheet .window-divider { margin-top:18px; }
    .phone .modal-caption { height:50px; }
    .desktop.phone .modal-veil { padding-top:50px; padding-bottom:50px; }
    .resize-frame .viewport { margin-right:5px; }
    .resize-edge { position:absolute; z-index:40; width:11px; height:11px; cursor:nwse-resize; }
    .resize-edge.n,.resize-edge.s { left:11px; right:11px; width:auto; height:5px; cursor:ns-resize; }
    .resize-edge.w,.resize-edge.e { top:11px; bottom:11px; height:auto; width:5px; cursor:ew-resize; }
    .resize-edge.ne,.resize-edge.sw { cursor:nesw-resize; }
    .resize-edge.n,.resize-edge.ne,.resize-edge.nw { top:0; }
    .resize-edge.s,.resize-edge.se,.resize-edge.sw { bottom:0; }
    .resize-edge.w,.resize-edge.nw,.resize-edge.sw { left:0; }
    .resize-edge.e,.resize-edge.ne,.resize-edge.se { right:0; }
    """;

    private Window? window;
    private Action? invalidate;
    private DeferredCaption? deferredCaption;
    private PopupResize? popupResize;
    private bool hideOnMinimize;

    public void Attach(Window host, Action redraw)
    {
        window = host;
        invalidate = redraw;
        host.StateChanged += WindowChanged;
        host.TitleBarInsetsChanged += WindowChanged;
        var handle = host.TryGetPlatformHandle()?.HandleDescriptor;
        if (handle == "XID" || host.Decorations == WindowDecorations.None)
            deferredCaption = new DeferredCaption(host);
        if (host.Decorations == WindowDecorations.None) popupResize = new PopupResize(host);
        hideOnMinimize = handle == "wl_surface" && activation != null;
    }

    public void Detach()
    {
        if (window == null) return;
        window.StateChanged -= WindowChanged;
        window.TitleBarInsetsChanged -= WindowChanged;
        window = null;
        invalidate = null;
        deferredCaption = null;
        popupResize = null;
        activation?.Dispose();
    }

    private void WindowChanged(Window _) => invalidate?.Invoke();

    private void Minimize()
    {
        if (window == null) return;
        if (hideOnMinimize && activation?.TryHide(window, client) == true) return;
        window.Minimize();
    }

    public void BindCaption(Div region, Div? logo, bool sidebar = false)
    {
        // Interactive descendants stay clickable. Only the logo opens the Win32 system menu.
        if (deferredCaption != null) deferredCaption.Bind(region);
        else region.Attributes["data-window-region"] = "caption";
        if (logo == null) return;
        if (OperatingSystem.IsWindows()) logo.Attributes["data-window-region"] = "sysmenu";
        if (!OperatingSystem.IsMacOS() || window?.WindowState == WindowState.FullScreen) return;

        // AppKit keeps the real traffic lights. Stack the sidebar logo below them,
        // or leave room to their right when the narrow layout has no sidebar.
        var insets = window?.TitleBarInsets ?? Thickness.Zero;
        region.Style = sidebar
            ? $"padding-top:{(insets.Top > 0 ? (int)Math.Ceiling(insets.Top) : 28)}px;"
            : $"padding-left:{(insets.Left > 0 ? (int)Math.Ceiling(insets.Left) : 78)}px;";
    }

    public void AddControls(Div app, bool modal)
    {
        app.Class += " desktop";
        if (modal)
        {
            app.Class += " has-sheet";
            // A separate drag strip keeps the underlying page controls behind the scrim.
            var drag = new Div { Class = "modal-caption" };
            BindCaption(drag, null);
            app.Children.Add(drag);
        }
        if (!OperatingSystem.IsMacOS())
        {
            app.Class += " custom-controls";
            bool maximized = window?.IsMaximized == true;
            app.Children.Add(new Div
            {
                Class = "window-controls row",
                Children =
                [
                    new Div { Class = "window-divider" },
                    CaptionButton("minimize", hideOnMinimize ? "最小化到后台，再次启动可恢复窗口" : "最小化",
                        Icons.Minus, 18, Minimize),
                    CaptionButton("maximize", maximized ? "还原窗口" : "最大化",
                        maximized ? Icons.Copy : Icons.Square, 15, () => window?.ToggleMaximize()),
                    CaptionButton("close", "关闭窗口", Icons.X, 18, () => window?.Close())
                ]
            });
        }
        // AppKit and Windows 11 retain the system resize frame. The Linux
        // backends and borderless Win32 windows need explicit resize handles.
        if (window is { Resizable: true, WindowState: WindowState.Normal } host &&
            (OperatingSystem.IsLinux() || host.Decorations == WindowDecorations.None))
        {
            app.Class += " resize-frame";
            foreach (var edge in Edges)
            {
                var handle = new Div { Key = edge, Class = "resize-edge " + edge };
                if (popupResize != null) popupResize.Bind(handle, edge);
                else handle.Attributes["data-window-region"] = "resize-" + edge;
                app.Children.Add(handle);
            }
        }
    }

    private static readonly string[] Edges = ["n", "s", "e", "w", "nw", "ne", "sw", "se"];

    private static Button CaptionButton(string action, string label, SvgDocument icon, int size, Action click)
    {
        var button = new Button
        {
            Class = "window-button " + action,
            AriaLabel = label,
            OnClick = _ => click(),
            Children = [new Div
            {
                Class = "window-face",
                Children = [new Svg(icon) { Width = size, Height = size, Style = $"width:{size}px;height:{size}px;" }]
            }]
        };
        button.Attributes["title"] = label;
        button.Attributes["data-window-region"] = action;
        return button;
    }
}

// Xfwm can swallow a second click, and Win32 popup frames have no maximize box.
// Only begin a WM drag after movement. Wayland needs the original press serial
// so it stays on the framework's native caption path.
internal sealed class DeferredCaption(Window window)
{
    private TimeSpan? previousPress;
    private Point origin;
    private long? pointer;

    public void Bind(Div caption)
    {
        caption.OnPointerDown = Press;
        caption.OnPointerMove = Move;
        caption.OnPointerUp = Release;
        caption.OnPointerCancel = Release;
    }

    private void Press(PointerEvent e)
    {
        if (!e.IsPrimary || e.Button != PointerButtons.Left || e.DefaultPrevented) return;
        for (var node = e.Target; node != null && node != e.CurrentTarget; node = node.Parent)
        {
            if (!node.IsFocusable && node.Role != Role.Button && node.Tag != "button") continue;
            previousPress = null;
            return;
        }

        e.PreventDefault();
        var settings = window.PlatformSettings;
        var tolerance = e.PointerType == PointerType.Touch
            ? settings?.TouchDoubleClickDistance ?? 16 : settings?.DoubleClickDistance ?? 4;
        if (previousPress is { } last && e.Timestamp >= last &&
            e.Timestamp - last <= (settings?.DoubleClickTime ?? TimeSpan.FromMilliseconds(400)) &&
            Math.Abs(e.Position.X - origin.X) <= tolerance && Math.Abs(e.Position.Y - origin.Y) <= tolerance)
        {
            previousPress = null;
            window.ToggleMaximize();
            return;
        }
        previousPress = e.Timestamp;
        origin = e.Position;
        pointer = e.PointerId;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    private void Move(PointerEvent e)
    {
        if (pointer != e.PointerId ||
            (Math.Abs(e.Position.X - origin.X) < 2 && Math.Abs(e.Position.Y - origin.Y) < 2)) return;
        Release(e);
        previousPress = null;
        window.BeginDragMove();
    }

    private void Release(PointerEvent e)
    {
        if (pointer != e.PointerId) return;
        pointer = null;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }
}

// Older Win32 hosts can interpret a resize on a frameless popup as a move.
// Capture one pointer and keep the opposite edges anchored in logical pixels.
internal sealed class PopupResize(Window window)
{
    private long? pointer;
    private Point start, position;
    private Size size;
    private string edge = "";

    public void Bind(Div handle, string direction)
    {
        handle.Attributes["data-edge"] = direction;
        handle.OnPointerDown = Press;
        handle.OnPointerMove = Move;
        handle.OnPointerUp = Release;
        handle.OnPointerCancel = Release;
    }

    private void Press(PointerEvent e)
    {
        if (!e.IsPrimary || e.Button != PointerButtons.Left || pointer != null ||
            e.CurrentTarget?.GetAttribute("data-edge") is not { } direction) return;
        e.PreventDefault();
        position = window.Position;
        size = window.ClientSize;
        start = e.Position;
        edge = direction;
        pointer = e.PointerId;
        e.CurrentTarget.SetPointerCapture(e.PointerId);
    }

    private void Move(PointerEvent e)
    {
        if (pointer != e.PointerId || window.WindowState != WindowState.Normal) return;
        var current = window.Position;
        float dx = current.X - position.X + e.Position.X - start.X;
        float dy = current.Y - position.Y + e.Position.Y - start.Y;
        float width = size.Width + (edge.Contains('w') ? -dx : edge.Contains('e') ? dx : 0);
        float height = size.Height + (edge.Contains('n') ? -dy : edge.Contains('s') ? dy : 0);
        width = (float)Math.Clamp(width, window.MinWidth ?? 1, window.MaxWidth ?? double.MaxValue);
        height = (float)Math.Clamp(height, window.MinHeight ?? 1, window.MaxHeight ?? double.MaxValue);
        window.Resize(new Size(width, height));
        if (edge.Contains('w') || edge.Contains('n'))
            window.Position = new Point(position.X + (edge.Contains('w') ? size.Width - width : 0),
                position.Y + (edge.Contains('n') ? size.Height - height : 0));
    }

    private void Release(PointerEvent e)
    {
        if (pointer != e.PointerId) return;
        pointer = null;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }
}
