using Android.Content;
using Android.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AwaConnect.Mobile;

// Owned by the foreground Service, not its Activity. Never bind the
// process to a network or copy network identifiers into the Agent.
internal sealed class NetworkAvailability : ConnectivityManager.NetworkCallback
{
    private ConnectivityManager? manager;
    private long current;

    internal static NetworkAvailability? Watch(Context context)
    {
        try
        {
            if (context.ApplicationContext?.GetSystemService(Context.ConnectivityService)
                is not ConnectivityManager cm) return null;
            var callback = new NetworkAvailability { manager = cm };
            cm.RegisterDefaultNetworkCallback(callback);
            return callback;
        }
        catch (Java.Lang.RuntimeException)
        {
            // A restricted device or a callback quota must not prevent
            // startup. The normal reconnect timer still works.
            return null;
        }
    }

    public override void OnAvailable(Network network)
    {
        if (Volatile.Read(ref manager) == null) return;
        Interlocked.Exchange(ref current, network.NetworkHandle);
        NetworkHint.Available();
    }

    public override void OnLost(Network network)
    {
        // A late loss for Wi-Fi must not invalidate a newer cellular default.
        var handle = network.NetworkHandle;
        if (Volatile.Read(ref manager) != null &&
            Interlocked.CompareExchange(ref current, 0, handle) == handle)
            NetworkHint.Lost();
    }

    internal void Unregister()
    {
        var cm = Interlocked.Exchange(ref manager, null);
        if (cm is null) return;
        try { cm.UnregisterNetworkCallback(this); }
        catch (Java.Lang.RuntimeException) { }
    }
}

internal static partial class NetworkHint
{
    [LibraryImport("awaconnect_core", EntryPoint = "awa_network_available_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void Available();

    [LibraryImport("awaconnect_core", EntryPoint = "awa_network_lost_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void Lost();
}
