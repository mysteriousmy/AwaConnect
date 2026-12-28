using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using AwaConnect.UI;
using AwAUI.Android;
using AwAUI.Text;

namespace AwaConnect.Mobile;

[Activity(Name = "org.awaconnect.mobile.MainActivity", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTop, WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout |
        ConfigChanges.SmallestScreenSize | ConfigChanges.UiMode | ConfigChanges.KeyboardHidden | ConfigChanges.Density)]
[MetaData("android.app.shortcuts", Resource = "@xml/shortcuts")]
public sealed class MainActivity : AwAUIAndroidActivity, IServiceConnection
{
    private const string SoftwareAction = "org.awaconnect.mobile.SOFTWARE";
    // FontCollection owns system font file mappings. Reuse those across
    // Activity recreation, keeping shaped text and window state per view.
    private static readonly FontCollection Fonts = SystemFonts.CreateCollection();
    private static WindowSession? active;
    private MobileClient? client;
    private bool trackingService;
    private const int VpnRequest = 0x4158;
    private TaskCompletionSource<bool>? vpnApproval;
    internal Task<bool> ApproveNetwork(CancellationToken cancel)
    {
        var pending=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(()=>
        {
            if (IsFinishing||IsDestroyed||cancel.IsCancellationRequested||vpnApproval!=null)
            {
                pending.TrySetResult(false);
                return;
            }
            try
            {
                using var prompt=Android.Net.VpnService.Prepare(this);
                if(prompt==null)pending.TrySetResult(true);
                else
                {
                    vpnApproval=pending;
                    StartActivityForResult(prompt,VpnRequest);
                }
            }
            catch(Java.Lang.RuntimeException){vpnApproval=null;pending.TrySetResult(false);}
        });
        return pending.Task.WaitAsync(cancel);
    }
    private const int InvitationRequest = 0x4157;
    private const int CameraRequest = 0x4159;
    private TaskCompletionSource<string?>? scan;
    private TaskCompletionSource<Android.Net.Uri?>? picker;

    internal Task<string?> ScanPair(CancellationToken cancel)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed || cancel.IsCancellationRequested || scan != null)
            {
                completion.TrySetResult(null);
                return;
            }
            try
            {
                using var intent = new Intent(this, typeof(PairCameraActivity));
                scan = completion;
                StartActivityForResult(intent, CameraRequest);
            }
            catch (Java.Lang.RuntimeException)
            {
                scan = null;
                completion.TrySetException(new IOException("No camera"));
            }
        });
        return completion.Task.WaitAsync(cancel);
    }

    // Only transient read access. Never persist a URI grant or copy the
    // invitation into the app's storage. Keep AwAUI's request range separate.
    internal Task<Android.Net.Uri?> SelectInvitation(CancellationToken cancel, string type)
    {
        var completion = new TaskCompletionSource<Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed || cancel.IsCancellationRequested || picker != null)
            {
                completion.TrySetResult(null);
                return;
            }
            try
            {
                using var select = new Intent(Intent.ActionGetContent);
                select.AddCategory(Intent.CategoryOpenable);
                select.SetType(type);
                select.PutExtra(Intent.ExtraLocalOnly, true);
                picker = completion;
                StartActivityForResult(select, InvitationRequest);
            }
            catch (Exception error) when (error is ActivityNotFoundException or Java.Lang.SecurityException
                                         or Java.Lang.IllegalStateException)
            {
                picker = null;
                completion.TrySetException(new IOException("No file picker"));
            }
        });
        return completion.Task.WaitAsync(cancel);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode == CameraRequest)
        {
            var pendingScan = scan;
            scan = null;
            if (resultCode == Result.FirstUser) pendingScan?.TrySetException(new UnauthorizedAccessException());
            else if (resultCode == Result.Ok && data?.GetStringExtra("pair") is string text) pendingScan?.TrySetResult(text);
            else if (resultCode == Result.Canceled) pendingScan?.TrySetResult(null);
            else pendingScan?.TrySetException(new IOException("Camera unavailable"));
            return;
        }
        if(requestCode==VpnRequest)
        {
            var previous=vpnApproval;
            vpnApproval=null;
            previous?.TrySetResult(resultCode==Result.Ok);
            return;
        }
        if (requestCode != InvitationRequest)
        {
            base.OnActivityResult(requestCode, resultCode, data);
            return;
        }
        var pending = picker;
        picker = null;
        if (resultCode != Result.Ok) pending?.TrySetResult(null);
        else if (data?.Data is { Scheme: "content" } uri) pending?.TrySetResult(uri);
        else pending?.TrySetException(new InvalidDataException());
    }

    protected override IDisposable OnAttachPlatform(AndroidPlatform platform, Bundle? savedInstanceState)
    {
        // Activity callbacks are serialized on the main thread, but a
        // CLEAR_TASK launch may create our replacement before OnDestroy.
        // AwAUI allows just one Application per process. Release the old
        // single-view session first, leaving the :agent service alone.
        active?.Dispose();
        // A launcher shortcut can recover a broken GLES display even when
        // no in-app control is visible. It selects only this activity's
        // renderer, without modifying the device or the separate service.
        bool software = Intent?.Action == SoftwareAction ||
            Build.Fingerprint?.Contains("generic", StringComparison.OrdinalIgnoreCase) == true ||
            Build.Hardware is "ranchu" or "goldfish";
        var builder = AndroidAppBuilder.Create();
        try
        {
            builder.UseTextEngine(new DefaultTextEngine(Fonts));
            if (software) builder.UseSoftwareRenderer();
            client = new MobileClient(this, software);
            var view = builder.Attach(platform, _ => new ConnectApplication(client));
            return active = new WindowSession(builder, view);
        }
        catch
        {
            client?.Dispose();
            builder.Dispose();
            throw;
        }
    }

    private sealed class WindowSession(AndroidAppBuilder builder, IDisposable view) : IDisposable
    {
        public void Dispose()
        {
            // The old activity may still deliver OnDestroy after replacement.
            if (!ReferenceEquals(active, this)) return;
            active = null;
            try { view.Dispose(); }
            finally { builder.Dispose(); }
        }
    }

    protected override void OnDestroy()
    {
        vpnApproval?.TrySetCanceled();vpnApproval=null;
        scan?.TrySetCanceled();
        scan = null;
        picker?.TrySetCanceled();
        picker = null;
        try { base.OnDestroy(); }
        finally
        {
            client?.Dispose();
            client = null;
        }
    }

    protected override void OnStart()
    {
        UiMemory.Shown();
        base.OnStart();
        client?.SetVisible(true);
        // The visible screen depends on the agent. Tell Android about that
        // dependency without AutoCreate: a stopped service must stay stopped.
        using var intent = new Intent(this, typeof(AgentService));
        try
        {
            BindService(intent, this, Bind.AdjustWithActivity);
            // Android also requires unbinding if BindService returned false.
            trackingService = true;
        }
        catch (Java.Lang.SecurityException) { }
    }

    protected override void OnResume()
    {
        base.OnResume();
        // The exemption screen has no reliable result code. Re-read both
        // system policies when coming back, including after cancellation.
        client?.RefreshBackground();
    }

    protected override void OnStop()
    {
        client?.SetVisible(false);
        if (trackingService)
        {
            trackingService = false;
            UnbindService(this);
        }
        base.OnStop();
        UiMemory.Hidden(scan is null && picker is null && vpnApproval is null);
    }

    // The software renderer can leave tens of MiB of temporary glyph and
    // frame storage committed when its frame clock stops. Return pages only
    // in the UI process, after a sustained absence. No Activity, view or
    // agent is captured by the delayed work.
    private static class UiMemory
    {
        private static int visible, generation;
        private static long nextTrim;

        internal static void Shown()
        {
            Interlocked.Increment(ref visible);
            Interlocked.Increment(ref generation);
        }

        internal static void Hidden(bool idle)
        {
            if (Interlocked.Decrement(ref visible) == 0 && idle)
                _ = TrimAfterPause(Interlocked.Increment(ref generation));
        }

        private static async Task TrimAfterPause(int ticket)
        {
            var wait = Math.Max(1500, Volatile.Read(ref nextTrim) - System.Environment.TickCount64);
            await Task.Delay((int)wait).ConfigureAwait(false);
            if (ticket != Volatile.Read(ref generation) || Volatile.Read(ref visible) != 0) return;
            if (GC.GetTotalMemory(false) < 24L * 1024 * 1024 &&
                GC.GetGCMemoryInfo().TotalCommittedBytes < 32L * 1024 * 1024) return;
            Volatile.Write(ref nextTrim, System.Environment.TickCount64 + 10000);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }

    // The binding conveys lifecycle only. Commands still require the
    // authenticated, same-UID socket and a current IPC token.
    public void OnServiceConnected(ComponentName? name, IBinder? service) { }
    public void OnServiceDisconnected(ComponentName? name) { }
}

internal sealed class MobileClient(MainActivity activity, bool software) : LocalClient(AgentService.StatePath(activity))
{
    private const string LocalNetwork = "android.permission.ACCESS_LOCAL_NETWORK";
    public override bool CanStart => true;
    public override bool SystemVpn => true;
    private volatile BackgroundAccess background = BackgroundAccess.Unknown;
    private volatile bool canRequest;
    public override BackgroundAccess Background => background;
    public override bool CanRequestBackground => canRequest;
    // Android's battery exemption does not report ColorOS' separate
    // background activity policy. Never claim the vendor switch is enabled.
    public override bool OemBatteryControl { get; } =
        HasOemBatteryControl(Build.Manufacturer) || HasOemBatteryControl(Build.Brand);

    private static bool HasOemBatteryControl(string? name) =>
        name?.ToLowerInvariant() is "oneplus" or "oppo" or "realme";

    internal void RefreshBackground()
    {
        canRequest = false;
        try
        {
            bool? exempt = (activity.GetSystemService(Context.PowerService) as PowerManager)
                ?.IsIgnoringBatteryOptimizations(activity.PackageName);
            canRequest = exempt == false;
            bool restricted = OperatingSystem.IsAndroidVersionAtLeast(28) &&
                activity.GetSystemService(Context.ActivityService) is ActivityManager { IsBackgroundRestricted: true };
            background = restricted ? BackgroundAccess.Restricted :
                exempt switch { true => BackgroundAccess.Allowed, false => BackgroundAccess.Optimized, _ => BackgroundAccess.Unknown };
        }
        catch (Java.Lang.RuntimeException) { background = BackgroundAccess.Unknown; }
    }

    // The core feature is keeping TCP/UDP listeners reachable with another
    // app in front. Never ask at launch or silently retry a declined prompt.
    public override void RequestBackground() => activity.RunOnUiThread(() =>
    {
        if (activity.IsFinishing || activity.IsDestroyed) return;
        RefreshBackground();
        if (background == BackgroundAccess.Allowed) return;
        if (canRequest &&
            OpenSettings(Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations)) return;
        OpenSettings(Android.Provider.Settings.ActionApplicationDetailsSettings);
    });

    private bool OpenSettings(string action)
    {
        try
        {
            using var uri = Android.Net.Uri.Parse("package:" + activity.PackageName);
            using var intent = new Intent(action, uri);
            activity.StartActivity(intent);
            return true;
        }
        catch (Java.Lang.RuntimeException) { return false; }
    }
    public override async Task<string?> StartAdapterAsync(AdapterRequest launch,CancellationToken cancel)
    {
        if(!ValidAdapter(launch))return "vpn_plan_changed";
        if(!VirtualNetwork.Supported(launch))return "gateway_unavailable";
        if(VirtualNetwork.Conflicts(activity,launch))return "subnet_overlap";
        if(!await activity.ApproveNetwork(cancel).ConfigureAwait(false))return "vpn_permission";
        var started=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.RunOnUiThread(()=>
        {
            if(activity.IsFinishing||activity.IsDestroyed||cancel.IsCancellationRequested){started.TrySetResult(false);return;}
            try{
                using var intent=new Intent(activity,typeof(VirtualNetwork));
                intent.PutExtra("reviewed",System.Text.Json.JsonSerializer.Serialize(launch,AgentJson.Default.AdapterRequest));
                started.TrySetResult(activity.StartForegroundService(intent)!=null);
            }
            catch(Java.Lang.RuntimeException){started.TrySetResult(false);}
        });
        if(!await started.Task.WaitAsync(cancel).ConfigureAwait(false))return "vpn_service_failed";
        var result=await WaitForAdapterAsync(launch,cancel).ConfigureAwait(false);
        return result=="adapter_unavailable"?"vpn_unavailable":result;
    }
    public override bool SoftwareDisplay => software;
    protected override string UnavailableError =>
        Directory.Exists(AgentService.KeyFailure(DirectoryPath)) ? "keystore_unavailable" :
        Directory.Exists(AgentService.ForegroundFailure(DirectoryPath)) ? "foreground_denied" :
        base.UnavailableError;
    public override bool NeedsLocalPermission => OperatingSystem.IsAndroidVersionAtLeast(37) &&
        activity.CheckSelfPermission(LocalNetwork) != Permission.Granted;

    public override bool CanScanPair { get; } = activity.PackageManager?.HasSystemFeature("android.hardware.camera.any") == true;
    public override Task<string?> ScanPairAsync(CancellationToken cancel) => activity.ScanPair(cancel);

    public override Task<string?> PickInvitationAsync(AwAUI.Platform.StorageProvider files, CancellationToken cancel, bool pairing=false) =>
        PickLocalAsync(false, cancel, pairing);
    public override Task<string?> PickPairImageAsync(AwAUI.Platform.StorageProvider files, CancellationToken cancel) =>
        PickLocalAsync(true, cancel);

    private async Task<string?> PickLocalAsync(bool image, CancellationToken cancel, bool pairing=false)
    {
        var uri = await activity.SelectInvitation(cancel, image ? "image/*" : "*/*").ConfigureAwait(false);
        if (uri == null) return null;
        // A provider can block, so keep all file I/O off the UI thread.
        return await Task.Run(async () =>
        {
            await using var stream = activity.ContentResolver?.OpenInputStream(uri) ?? throw new IOException();
            return image ? await ReadPairImageAsync(stream, cancel).ConfigureAwait(false) :
                await ReadInvitationAsync(stream, cancel, pairing).ConfigureAwait(false);
        }, cancel).WaitAsync(TimeSpan.FromSeconds(12), cancel).ConfigureAwait(false);
    }

    public override void ManageLocalPermission()
    {
        activity.RunOnUiThread(() =>
        {
            if (activity.IsFinishing || activity.IsDestroyed) return;
            OpenSettings(Android.Provider.Settings.ActionApplicationDetailsSettings);
        });
    }

    private bool askedPermissions;

    private void AskPermissions(CancellationToken cancel)
    {
        if (askedPermissions || !IsVisible || activity.IsFinishing || activity.IsDestroyed ||
            cancel.IsCancellationRequested) return;
        try
        {
            List<string> requests = [];
            if (NeedsLocalPermission && !activity.ShouldShowRequestPermissionRationale(LocalNetwork))
                requests.Add(LocalNetwork);
            if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
                activity.CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted &&
                !activity.ShouldShowRequestPermissionRationale(Android.Manifest.Permission.PostNotifications))
                requests.Add(Android.Manifest.Permission.PostNotifications);
            if (requests.Count == 0) return;
            activity.RequestPermissions(requests.ToArray(), 100);
            askedPermissions = true;
        }
        catch (Java.Lang.RuntimeException) { } // The running agent is independent of this dialog.
    }

    public override async Task<bool> StartAsync(CancellationToken cancel)
    {
        activity.RunOnUiThread(() =>
        {
            if (activity.IsFinishing || activity.IsDestroyed || cancel.IsCancellationRequested) return;
            try
            {
                using var intent = new Intent(activity, typeof(AgentService));
                activity.StartForegroundService(intent);
            }
            catch (Exception error) when (error is Java.Lang.IllegalStateException or Java.Lang.SecurityException)
            {
                AgentService.SetMarker(AgentService.ForegroundFailure(DirectoryPath), true);
            }
        });
        for (var i = 0; i < 45 && !cancel.IsCancellationRequested; i++)
        {
            await Task.Delay(100, cancel).ConfigureAwait(false);
            if (!File.Exists(Path.Combine(DirectoryPath, "ipc.json")) || !(await GetStatusAsync(cancel)).Ok) continue;
            // Opening a system prompt may pause the activity. Wait until
            // the agent has actually started and authenticated over IPC.
            activity.RunOnUiThread(() => AskPermissions(cancel));
            return true;
        }
        return false;
    }
}
