using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AwaConnect.Agent;
#if WEB_CONSOLE
using System.IO.Compression;
using System.Security.Cryptography;
#endif

namespace AwaConnect.Mobile;

[Service(Name = "org.awaconnect.mobile.AgentService", Process = ":agent", Exported = false,
    ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class AgentService : Service
{
    private const string Channel = "network";
    private const string StopAction = "org.awaconnect.mobile.STOP";
    // Android may start the next Service while the old native runtime is
    // still releasing the profile lock. Only background workers wait here.
    private static readonly System.Threading.Lock Worker = new();
    private Task? agent;
    private CancellationTokenSource? closing;
    private NetworkAvailability? network;

    internal static string StatePath(Context context)
    {
        // The Rust agent binds net.sock below canonicalize(state). On the
        // owner profile /data/user/0 and /data/data may name the same app.
        // Resolve the OS-provided parent before comparing in either process.
        // Do not follow a symlink in state itself or trust a caller's path.
        using var parent = context.NoBackupFilesDir!;
        try { return Path.Combine(parent.CanonicalPath, "state"); }
        catch (Java.IO.IOException) { return Path.Combine(parent.AbsolutePath, "state"); }
    }

    internal static string KeyFailure(string state) =>
        Path.Combine(Path.GetDirectoryName(state)!, "identity-unavailable");

    internal static string ForegroundFailure(string state) =>
        Path.Combine(Path.GetDirectoryName(state)!, "foreground-denied");

    // Startup failures happen before IPC opens. Empty private directories
    // communicate the cause without persisting exceptions or credentials.
    internal static void SetMarker(string marker, bool failed)
    {
        try
        {
            if (failed) Directory.CreateDirectory(marker);
            else if (Directory.Exists(marker)) Directory.Delete(marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Private visibility binding for MainActivity only. No command API.
    private Binder? visibility;
    public override IBinder OnBind(Intent? intent) => visibility ??= new Binder();

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == StopAction)
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        var data = StatePath(this);
        try
        {
            ShowNotification();
            SetMarker(ForegroundFailure(data), false);
        }
        catch (Exception ex) when (ex is Java.Lang.IllegalStateException or Java.Lang.SecurityException)
        {
            // Android can schedule a sticky restart and still deny foreground
            // promotion. Do not run the transport, crash or retry in a loop.
            SetMarker(ForegroundFailure(data), true);
            StopSelf(startId);
            return StartCommandResult.NotSticky;
        }
        if (agent is not { IsCompleted: false })
        {
            network ??= NetworkAvailability.Watch(this);
            // A sticky restart has no new user intent. Only an explicit
            // launch may create an identity or initialize a missing profile.
            var initialize = intent is not null;
            closing?.Dispose();
            closing = new CancellationTokenSource();
            var cancel = closing.Token;
            agent = Task.Factory.StartNew(() =>
            {
                try
                {
                    lock (Worker)
                    {
                        if (cancel.IsCancellationRequested) return;
                        SetMarker(KeyFailure(data), false);
                        if (!DeviceKey.Install())
                        {
                            SetMarker(KeyFailure(data), true);
                            return;
                        }
                        List<string> args = ["run", "--data", data];
                        if (initialize) args.AddRange(["--init-name", "Android"]);
#if WEB_CONSOLE
                        if (InstallWeb() is string path) args.AddRange(["--web-root", path]);
#endif
                        if (cancel.IsCancellationRequested) return;
                        if (AgentRuntime.Execute(args.ToArray(), cancel) == 3)
                            SetMarker(KeyFailure(data), true);
                    }
                }
                finally { if (!cancel.IsCancellationRequested) StopSelf(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        // Allow Android to restore this user-started foreground service
        // after memory pressure. StopAction and normal agent shutdown call
        // StopSelf. No boot receiver, alarms, or redelivery of commands.
        return StartCommandResult.Sticky;
    }

#if WEB_CONSOLE
    // Only the signed APK supplies these assets. A partial extraction must
    // never become the active console, or prevent the foreground service.
    private string? InstallWeb()
    {
        try
        {
            const string asset = "wwwroot.zip";
            var root = Path.Combine(NoBackupFilesDir!.AbsolutePath, "web");
            Directory.CreateDirectory(root);
            using var source = Assets!.Open(asset);
            var digest = Convert.ToHexString(SHA256.HashData(source));
            var current = Path.Combine(root, digest);
            if (File.Exists(Path.Combine(current, "index.html"))) return current;
            var staging = Path.Combine(root, "staging");
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            using var bundle = Assets.Open(asset);
            ZipFile.ExtractToDirectory(bundle, staging);
            Directory.Move(staging, current);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (name.Length == 64 && name.All(char.IsAsciiHexDigit) && name != digest)
                    Directory.Delete(dir, true);
            }
            return current;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Java.IO.IOException)
        {
            return null;
        }
    }
#endif

    private void ShowNotification()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        using var channel = new NotificationChannel(Channel, "设备连接", NotificationImportance.Low);
        manager.CreateNotificationChannel(channel);
        const PendingIntentFlags flags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
        var launch = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)), flags);
        var stop = PendingIntent.GetService(this, 1, new Intent(this, typeof(AgentService)).SetAction(StopAction), flags);
        using var action = new Notification.Action.Builder(null, "停止服务", stop).Build();
        using var notification = new Notification.Builder(this, Channel)
            .SetSmallIcon(Resource.Drawable.notify)
            .SetContentTitle("AwaConnect")
            .SetContentText("设备服务运行中 · 点按管理连接")
            .SetOnlyAlertOnce(true)
            .SetOngoing(true)
            .SetShowWhen(false)
            .SetCategory(Notification.CategoryService)
            .SetContentIntent(launch)
            .AddAction(action)
            .Build();
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            StartForeground(20, notification, ForegroundService.TypeConnectedDevice);
        else
            StartForeground(20, notification);
    }

    public override void OnDestroy()
    {
        closing?.Cancel();
        closing?.Dispose();
        network?.Unregister();
        network = null;
        visibility?.Dispose();
        visibility = null;
        StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }
}
