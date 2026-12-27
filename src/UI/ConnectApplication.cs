using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwaConnect.UI;

// Single-view hosts share the dashboard but have no desktop window manager.
public interface IDesktopTitleBar
{
    string StyleSheet { get; }
    void Attach(Window window, Action invalidate);
    void Detach();
    void BindCaption(Div region, Div? logo, bool sidebar = false);
    void AddControls(Div app, bool modal);
}

public sealed class ConnectApplication(ControlClient client, IDesktopTitleBar? titleBar = null) : Application
{
    public static string VersionSummary =>
        $"AwaConnect {UiVersions.Client}\nAwAUI {UiVersions.AwAUI}\nAwAUI.Arc.Primitives {UiVersions.Arc}";

    internal static string RendererName => Current?.Lifetime switch
    {
        DesktopApplicationLifetime desktop => desktop.MainWindow?.Host?.BackendName ?? "—",
        SingleViewApplicationLifetime single => single.Host?.BackendName ?? "—",
        _ => "—"
    };

    public override void Initialize()
    {
        ArcControls.Register();
        ArcTheme.Register();
        ArcTheme.Apply(theme => theme.Dark().Accent("#48E4BD").Motion(ArcMotionLevel.Full));
    }

    public override void OnFrameworkInitializationCompleted()
    {
        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                var options = new WindowOptions
                {
                    Title = "AwaConnect",
                    AppId = "org.awaconnect.desktop",
                    Size = new Size(1240, 824),
                    MinWidth = 390,
                    MinHeight = 530,
                    Theme = WindowTheme.Dark
                };
                if (titleBar != null)
                {
                    // Only Windows 11+ can suppress the DWM frame without giving
                    // up native Snap Layouts. Older Win32 hosts need a popup frame.
                    options.Decorations = OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                        ? WindowDecorations.None : WindowDecorations.ExtendClientArea;
                    options.BorderColor = Color.Transparent;
                }
                // WorkingArea is already scaled to logical pixels and excludes the taskbar.
                if (OperatingSystem.IsWindows() && Platform.Screens is { IsSupported: true } screens &&
                    screens.Primary.WorkingArea is { Width: > 0, Height: > 0 } work)
                    options.Size = new Size(Math.Clamp(work.Width - 32, 390, options.Size.Width),
                        Math.Clamp(work.Height - 32, 530, options.Size.Height));
                desktop.MainWindow = new Window(options) { Content = new Dashboard(client, titleBar) };
                desktop.MainWindow.StateChanged += w => client.SetVisible(w.WindowState != WindowState.Minimized);
                break;
            case SingleViewApplicationLifetime single:
                single.MainView = new Dashboard(client);
                break;
        }
    }
}
