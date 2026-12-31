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
    internal static bool Supported(AdapterRequest request)=>!request.RequiresExitUid && request.Plans().All(p=>
        p.Network.Kind!="bridge" && (!p.Publish || p.Network.Subnet==null && p.Network.Kind!="exit"));

    internal static bool Conflicts(Context context,AdapterRequest request)
    {
        try
        {
            if(context.GetSystemService(ConnectivityService) is not ConnectivityManager manager ||
               manager.ActiveNetwork is not { } active ||
               manager.GetLinkProperties(active)?.Routes is not { } routes)return true;
            var local=NetAddress.Parse(request.Local);
            IPNetwork? segment=null;
            if(request.Plan.Network.DirectedBroadcast!=null)
            {
                var start=local.GetAddressBytes();
                start[3]&=252;
                segment=new IPNetwork(new NetAddress(start),30);
            }
            foreach(var route in routes)
            {
                if(route.Destination is not { PrefixLength:>0 } dest||
                    dest.Address?.GetAddress() is not { } bytes)continue;
                var address=new NetAddress(bytes);
                if(bytes.Length==16)
                {
                    var ipv6=new IPNetwork(address,dest.PrefixLength);
                    if(request.Plans().Any(p=>p.Network.Dual &&
                        (ipv6.Contains(NetAddress.Parse(AdapterRequest.Local6(p))) ||
                         ipv6.Contains(NetAddress.Parse(AdapterRequest.Destination6(p)))||
                         !p.Publish&&p.Network.OtherMembers().Any(m=>m.V6!=null&&ipv6.Contains(NetAddress.Parse(m.V6))))))return true;
                    continue;
                }
                if(bytes.Length!=4)continue;
                var existing=new IPNetwork(address,dest.PrefixLength);
                if(existing.Contains(local) || segment is { } block && block.Contains(address))return true;
                foreach(var p in request.Plans()){
                    if(p.RoutesPeer && existing.Contains(NetAddress.Parse(AdapterRequest.Destination(p)))||
                        !p.Publish&&p.Network.OtherMembers().Any(m=>existing.Contains(NetAddress.Parse(m.V4))))return true;
                    if(!p.Publish)foreach(var text in p.LocalSubnets())
                        if(!IPNetwork.TryParse(text,out var net) || existing.Contains(net.BaseAddress)||net.Contains(address))return true;
                }
            }
            return false;
        }
        catch(Exception e) when(e is Java.Lang.RuntimeException or ArgumentException or FormatException){return true;}
    }

    // Android 8 through 12 do not have excludeRoute. Use the same compact
    // positive list on every version. Never include LANs or shared addresses.
    private static void AddInternet(VpnService.Builder builder)
    {
        using var stream=typeof(VirtualNetwork).Assembly.GetManifestResourceStream("AwaConnect.ExitExclusions")
            ??throw new InvalidOperationException();
        using var reader=new StreamReader(stream);
        var special=new List<IPNetwork>();
        while(reader.ReadLine() is { } entry)special.Add(IPNetwork.Parse(entry));
        if(special.Count==0)throw new InvalidOperationException();
        void Add(uint start,int bits)
        {
            var address=new NetAddress(new byte[]{(byte)(start>>24),(byte)(start>>16),(byte)(start>>8),(byte)start});
            var range=new IPNetwork(address,bits);
            bool split=false;
            foreach(var excluded in special)
            {
                if(excluded.Contains(address) && excluded.PrefixLength<=bits)return;
                if(range.Contains(excluded.BaseAddress))split=true;
            }
            if(!split){builder.AddRoute(address.ToString(),bits);return;}
            if(bits>=32)throw new InvalidOperationException();
            Add(start,bits+1);
            Add(start|(1u<<(31-bits)),bits+1);
        }
        Add(0,0);
    }

    private ParcelFileDescriptor? Establish(AdapterRequest reviewed)
    {
        if(Prepare(this)!=null || Conflicts(this,reviewed))return null;
        using var builder=new VpnService.Builder(this);
        builder.SetSession("AwaConnect");
        builder.SetMtu(reviewed.Mtu);
        var directed=reviewed.Plan.Network.DirectedBroadcast;
        builder.AddAddress(reviewed.Local,directed==null?32:30);
        var routed=new HashSet<string>();
        if(reviewed.Plan.Network.Kind=="exit")AddInternet(builder);
        else
        {
            if(reviewed.Plans().FirstOrDefault(p=>p.Network.Dual) is { } first)
                builder.AddAddress(AdapterRequest.Local6(first),128);
            foreach(var p in reviewed.Plans())
            {
                var remote=AdapterRequest.Destination(p);
                if(p.RoutesPeer&&routed.Add(remote))builder.AddRoute(remote,32);
                if(p.Network.Dual)builder.AddRoute(AdapterRequest.Destination6(p),128);
                if(!p.Publish)foreach(var member in p.Network.OtherMembers()){
                    if(routed.Add(member.V4))builder.AddRoute(member.V4,32);
                    if(member.V6!=null&&routed.Add(member.V6))builder.AddRoute(member.V6,128);
                }
                if(!p.Publish)foreach(var cidr in p.LocalSubnets()){
                    var subnet=IPNetwork.Parse(cidr);
                    builder.AddRoute(subnet.BaseAddress.ToString(),subnet.PrefixLength);
                }
            }
            if(reviewed.Plans().Any(p=>p.Network.Kind=="discovery"))
            {
                if(directed!=null)builder.AddRoute(directed,32);
                builder.AddRoute("224.0.0.251",32);
                builder.AddRoute("239.0.0.0",8);
                builder.AddRoute("255.255.255.255",32);
                builder.AddRoute("ff02::fb",128);
                builder.AddRoute("ff02::c",128);
                builder.AddRoute("ff12::",16);
            }
        }
        // The agent and the Android UI must always reach peers over the underlay.
        builder.AddDisallowedApplication(PackageName!);
        builder.AllowFamily(Android.Systems.OsConstants.AfInet6);
        builder.SetBlocking(false);
        using var launch=PendingIntent.GetActivity(this,2,new Intent(this,typeof(MainActivity)),
            PendingIntentFlags.UpdateCurrent|PendingIntentFlags.Immutable);
        if(launch!=null)builder.SetConfigureIntent(launch);
        return builder.Establish();
    }

    public override StartCommandResult OnStartCommand(Intent? intent,StartCommandFlags flags,int startId)
    {
        if(closing!=null)return StartCommandResult.NotSticky;
        try
        {
            if(intent?.GetStringExtra("reviewed") is not { Length:>0 and <65536 } data||
               JsonSerializer.Deserialize(data,AgentJson.Default.AdapterRequest) is not { } reviewed ||
               !reviewed.Valid() || reviewed.Active || !Supported(reviewed) ||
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
                .SetContentText(reviewed.Plan.Network.Kind=="exit"?"公网 IPv4 出口 · 点按管理连接":"仅路由已授权地址 · 点按管理连接").SetOngoing(true)
                .SetContentIntent(launch).SetOnlyAlertOnce(true).Build();
            if(OperatingSystem.IsAndroidVersionAtLeast(29))StartForeground(21,notification,ForegroundService.TypeConnectedDevice);
            else StartForeground(21,notification);
            closing=new CancellationTokenSource();
            var cancel=closing.Token;
            _=Task.Factory.StartNew(()=>
            {
                ParcelFileDescriptor? fd=null;
                try
                {
                    // For an exit, wait until the authenticated path and both
                    // immutable declarations are ready before routing any traffic.
                    AgentRuntime.Execute(reviewed.Args,cancel,()=>
                    {
                        if(cancel.IsCancellationRequested || fd!=null)return -1;
                        fd=Establish(reviewed);
                        return fd?.Fd??-1;
                    });
                }
                finally
                {
                    try { fd?.Close(); } catch(Java.IO.IOException) { }
                    fd?.Dispose();
                    if(!cancel.IsCancellationRequested)StopSelfResult(startId);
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
