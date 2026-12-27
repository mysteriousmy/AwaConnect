using System.Net;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using AwaConnect.Agent;
using AwaConnect.UI;
using AgentJson=AwaConnect.UI.AgentJson;
using NetAddress=System.Net.IPAddress;

namespace AwaConnect.Mobile;

// Android owns the VPN interface. The VPN worker shares the service process
// with the Agent but has its own lifetime and never opens an outbound socket.
[Service(Name="org.awaconnect.mobile.VirtualNetwork",Process=":agent",Exported=false,
    Permission="android.permission.BIND_VPN_SERVICE",ForegroundServiceType=ForegroundService.TypeConnectedDevice)]
[IntentFilter(["android.net.VpnService"])]
[MetaData("android.net.VpnService.SUPPORTS_ALWAYS_ON",Value="false")]
public sealed class VirtualNetwork : VpnService
{
    private CancellationTokenSource? closing;
    internal static bool Conflicts(Context context,AdapterRequest request)
    {
        try
        {
            if(context.GetSystemService(ConnectivityService) is not ConnectivityManager manager ||
               manager.ActiveNetwork is not { } active ||
               manager.GetLinkProperties(active)?.Routes is not { } routes)return true;
            var local=NetAddress.Parse(request.Local);
            foreach(var route in routes)
            {
                if(route.Destination is not { PrefixLength:>0 } dest||
                    dest.Address?.GetAddress() is not { Length:4 } bytes)continue;
                var address=new NetAddress(bytes);
                var existing=new IPNetwork(address,dest.PrefixLength);
                if(existing.Contains(local))return true;
                foreach(var p in request.Plans()){
                    if(existing.Contains(NetAddress.Parse(AdapterRequest.Destination(p))))return true;
                    if(p.Network.Subnet is { } text && IPNetwork.TryParse(text,out var net) &&
                        (existing.Contains(net.BaseAddress)||net.Contains(address)))return true;
                }
            }
            return false;
        }
        catch(Exception e) when(e is Java.Lang.RuntimeException or ArgumentException or FormatException){return true;}
    }

    public override StartCommandResult OnStartCommand(Intent? intent,StartCommandFlags flags,int startId)
    {
        if(closing!=null)return StartCommandResult.NotSticky;
        try
        {
            if(intent?.GetStringExtra("reviewed") is not { Length:>0 and <65536 } data||
               JsonSerializer.Deserialize(data,AgentJson.Default.AdapterRequest) is not { } reviewed ||
               !reviewed.Valid() || reviewed.Active || reviewed.Plans().Any(p=>p.Publish&&p.Network.Subnet!=null) ||
               reviewed.Args[2]!=Path.Combine(AgentService.StatePath(this),"net.sock") ||
               reviewed.Args[4]!=Android.OS.Process.MyPid().ToString(System.Globalization.CultureInfo.InvariantCulture) ||
               Prepare(this)!=null || Conflicts(this,reviewed))
            {
                StopSelf();return StartCommandResult.NotSticky;
            }
            const string channel="network";
            var manager=(NotificationManager)GetSystemService(NotificationService)!;
            using var category=new NotificationChannel(channel,"设备连接",NotificationImportance.Low);
            manager.CreateNotificationChannel(category);
            using var launch=PendingIntent.GetActivity(this,2,new Intent(this,typeof(MainActivity)),
                PendingIntentFlags.UpdateCurrent|PendingIntentFlags.Immutable);
            using var notification=new Notification.Builder(this,channel)
                .SetSmallIcon(Resource.Drawable.notify).SetContentTitle("AwaConnect · 虚拟组网")
                .SetContentText("仅路由已授权地址 · 点按管理连接").SetOngoing(true)
                .SetContentIntent(launch).SetOnlyAlertOnce(true).Build();
            if(OperatingSystem.IsAndroidVersionAtLeast(29))StartForeground(21,notification,ForegroundService.TypeConnectedDevice);
            else StartForeground(21,notification);
            using var builder=new VpnService.Builder(this);
            builder.SetSession("AwaConnect");
            builder.SetMtu(reviewed.Mtu);
            builder.AddAddress(reviewed.Local,32);
            var routed=new HashSet<string>();
            foreach(var p in reviewed.Plans()){
                var remote=AdapterRequest.Destination(p);
                if((p.Publish||!p.Network.Mesh||p.Network.Subnet==null)&&routed.Add(remote))builder.AddRoute(remote,32);
                if(p.Network.Subnet is { } cidr){
                    var subnet=IPNetwork.Parse(cidr);
                    builder.AddRoute(subnet.BaseAddress.ToString(),subnet.PrefixLength);
                }
            }
            builder.AddDisallowedApplication(PackageName!);
            // Let unrelated IPv6 traffic follow the normal system route.
            builder.AllowFamily(Android.Systems.OsConstants.AfInet6);
            builder.SetBlocking(false);
            if(launch!=null)builder.SetConfigureIntent(launch);
            var fd=builder.Establish();
            if(fd==null){StopSelf();return StartCommandResult.NotSticky;}
            closing=new CancellationTokenSource();
            var cancel=closing.Token;
            _=Task.Factory.StartNew(()=>
            {
                using(fd)
                {
                    try
                    {
                        string number=fd.Fd.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        AgentRuntime.Execute([..reviewed.Args,"--fd",number],cancel);
                    }
                    finally
                    {
                        // The Rust side owns a duplicate. Disposing the JNI
                        // wrapper alone does not close the original TUN fd.
                        try { fd.Close(); } catch (Java.IO.IOException) { }
                        if(!cancel.IsCancellationRequested)StopSelf();
                    }
                }
            },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }
        catch(Exception e) when(e is Java.Lang.Exception or JsonException or InvalidOperationException or IOException)
        {StopSelf();}
        return StartCommandResult.NotSticky;
    }
    private void CancelAdapter()
    {
        var source=Interlocked.Exchange(ref closing,null);
        if(source==null)return;
        source.Cancel();
        source.Dispose();
    }
    public override void OnRevoke(){CancelAdapter();StopSelf();}
    public override void OnDestroy()
    {
        CancelAdapter();
        StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }
}
