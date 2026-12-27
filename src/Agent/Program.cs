using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AwaConnect.Agent;

internal static partial class Program
{
    [LibraryImport("awaconnect_core", EntryPoint = "awa_network_available_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void NetworkChanged();

    private static void OnAddressChanged(object? sender, EventArgs args) => NetworkChanged();

    private static bool WatchAddresses(bool enable)
    {
        // Linux and OpenWrt use an on-demand netlink socket in the core.
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return false;
        try
        {
            if (enable) NetworkChange.NetworkAddressChanged += OnAddressChanged;
            else NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            return enable;
        }
        catch (Exception error) when (error is Win32Exception or NotSupportedException
            or IOException or UnauthorizedAccessException)
        {
            // Notifications are optional. Keep the regular reconnect timer.
            return false;
        }
    }

    private static int Main(string[] args)
    {
        using var shutdown = new CancellationTokenSource();
        void Interrupt(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; shutdown.Cancel(); }
        var scm = OperatingSystem.IsWindows() && args is ["--data", _, "service-main"] or ["service-main"];
        if (!scm) Console.CancelKeyPress += Interrupt;
        using var signal = OperatingSystem.IsWindows() ? null :
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; shutdown.Cancel(); });
        var service = scm || args is ["run", ..] or ["--data", _, "run", ..] ||
            args is [var data, "run", ..] && data.StartsWith("--data=", StringComparison.Ordinal);
        var watching = service && WatchAddresses(true);
        try { return AgentRuntime.Execute(args, shutdown.Token); }
        finally
        {
            if (watching) WatchAddresses(false);
            if (!scm) Console.CancelKeyPress -= Interrupt;
        }
    }
}
