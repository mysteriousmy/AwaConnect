using System.Text.Json;
using AwAUI.UI;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private const int ConnectSeconds=30;
    private CancellationTokenSource? discovery, catalogRead;
    private IDisposable? showProgress;
    private double discoveryStart, nextCatalogRead;
    private int discoveryRound;
    private bool quickConnect, catalogStale, discoveryNetworkFailure;
    private string? catalogPath;
    private bool pendingChange;
    private readonly Dictionary<string,double> pendingCatalogs=[];
    private double lastAutomaticCatalog=double.NegativeInfinity;

    private string ConnectionStage => state.Personal.Transport switch {
        "tcp"=>"正在尝试 TCP 直连",
        "quic"=>"正在打洞，尝试 QUIC 直连",
        "relay"=>"正在连接中继",
        _ when state.Mode=="relay"=>"正在连接中继",
        _ when state.Personal.Tcp=>"正在尝试 QUIC / TCP 直连",
        _=>"正在打洞，尝试直连"
    };

    private static Node ConnectionProgress(string title,int round,int remaining)
    {
        remaining=Math.Clamp(remaining,0,ConnectSeconds);
        int elapsed=Math.Max(2,100*(ConnectSeconds-remaining)/ConnectSeconds);
        return Box("stack connect-progress",
            Box("row",Glyph(Link2,19,"fg-mint"),T(title,"strong fg-mint")),
            Box("connect-track",new Div{Class="connect-track-fill",Style=$"width:{elapsed}%;"}),
            Box("row",T($"第 {Math.Max(1,round)} 轮","small muted"),Space(),
                T(remaining>0?$"剩余 {remaining} 秒":"正在确认结果…","small muted")));
    }

    private Node ConnectingSheet()
    {
        var peer=discoveringPeer??selected;
        var form=Box("stack form",Info("目标设备",state.NameOf(peer)));
        if(busy)
        {
            int remaining=ConnectSeconds-(int)(clock.Elapsed.TotalSeconds-discoveryStart);
            var known=state.Devices.FirstOrDefault(d=>d.Id==peer);
            var label=known!=null&&state.LinkTo(known).Connected?"正在读取共享列表":
                ShowDiscovery(peer) && state.Personal.Helper is {Connected:true,Coordinated:true}
                    ?"正在通过辅助节点协调直连":ConnectionStage;
            int round=discoveryRound;
            if(state.Nat?.Traversal is {Outgoing:true,Retry:true,PreparingApp:false,DurationMs:null} retry)
            {
                label=retry.RetryLimit>0?$"正在更换端口 · 重试 {retry.RetryIndex}/{retry.RetryLimit}":"正在更换端口，重新尝试直连";
                round+=Math.Max(1,retry.RetryIndex);
            }
            form.Children.Add(ConnectionProgress(label,round,remaining));
            form.Children.Add(T("切换网络后，找到可用地址可能需要一点时间。无需反复点击。","paragraph"));
            form.Children.Add(Button("取消连接",CloseSheet));
        }
        else
        {
            if(discoveryNetworkFailure && ShowDiscovery(peer))form.Children.Add(DiscoveryDetails(peer,true));
            form.Children.Add(Actions("重试",()=>Discover(peer,quickConnect)));
        }
        return form;
    }

    private void CancelCatalogWork()
    {
        showProgress?.Dispose();
        showProgress=null;
        discovery?.Cancel();
        discovery?.Dispose();
        discovery=null;
        discoveringPeer=null;
        discoveryNetworkFailure=false;
        StopCatalogRead();
        pendingChange=false;
        catalogStale=false;
        catalogPath=null;
    }

    private static Offering[]? ReadOfferings(Reply reply,string peer,out string? path)
    {
        path=null;
        if(!reply.Ok)return null;
        try
        {
            var catalog=reply.Data.Deserialize(AgentJson.Default.Catalog);
            if(catalog?.Items is not { } list || !list.All(o=>o!=null&&o.Peer==peer))return null;
            if(catalog.Path is "direct" or "relay")path=Labels.Transport(catalog.Path,catalog.Carrier);
            return list;
        }
        catch(JsonException){return null;}
    }

    internal static bool RetryDiscovery(string? error) =>
        error is "direct_unreachable" or "peer_unreachable" or "relay_unreachable" or "path_timeout";

    // A complete catalog can repair already authorized listeners. Keep the
    // status poll running during a handover and read the post-repair state.
    private void Discover(string peer,bool quick=false)
    {
        if(busy)return;
        CancelCatalogWork();
        busy=true;
        issue=null;
        discoveringPeer=peer;
        quickConnect=quick;
        discoveryStart=clock.Elapsed.TotalSeconds;
        discoveryRound=1;
        int request=++operation;
        discovery=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        discovery.CancelAfter(TimeSpan.FromSeconds(ConnectSeconds));
        if(sheet!=Sheet.Connecting)
            showProgress=Root?.Clock?.Schedule(TimeSpan.FromMilliseconds(280),()=>{
                if(request!=operation||discovery==null)return;
                sheet=Sheet.Connecting;
                selected=peer;
                Invalidate();
            });
        Invalidate();
        _=RunDiscovery(peer,request,discovery.Token);
    }

    private async Task RunDiscovery(string peer,int request,CancellationToken token)
    {
        // Request the extra effort only for an explicit connection.
        // Background catalog refreshes and older agents keep their behavior.
        bool retry=state.Personal.Transport=="auto" && (state.Nat?.Profile is {CanRetry:true}
            || state.Online && !state.Independent && state.Mode=="auto" && state.Personal.TraversalRetries!=null
            || state.Personal.Helper is {Connected:true,Checks:true});
        bool managed=retry && state.Personal.TraversalRetries!=null;
        var command=new Request("discover"){Id=peer,Retry=retry?true:null};
        Reply response;
        Snapshot? refreshed=null;
        try
        {
            for(int round=1;;round++)
            {
                token.ThrowIfCancellationRequested();
                response=await client.SendAsync(command,token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if(response.Ok||!RetryDiscovery(response.Error)||managed)break;
                await Task.Delay(Math.Min(300*round,1200),token).ConfigureAwait(false);
                int next=round+1;
                Ui(()=>{if(request==operation&&discovery!=null){discoveryRound=next;Invalidate();}});
            }
            if(response.Ok)refreshed=(await client.GetStatusAsync(token).ConfigureAwait(false)).Data;
        }
        catch(OperationCanceledException){response=Reply.Fail("connection_timeout");}
        var items=ReadOfferings(response,peer,out var path);
        Ui(()=>{
            if(request!=operation||discovery==null)return;
            if(refreshed!=null && refreshed.Id==state.Id)Update(refreshed,null);
            if(request!=operation||discovery==null)return;
            var quick=quickConnect && refreshed!=null;
            bool changed=pendingChange;
            CancelCatalogWork();
            busy=false;
            if(client.RequiresLogin){ReturnToLogin(Labels.Event("auth_required"));return;}
            if(items==null)
            {
                discoveryNetworkFailure=response.Error is "connection_timeout" or "direct_unreachable" or "peer_unreachable" or "path_timeout";
                string reason=response.Error=="connection_timeout"?state.Personal.Transport switch {
                    "quic"=>"QUIC 直连超时。请检查对端 UDP 地址，或在设置中改为自动选择。",
                    "tcp"=>"TCP 直连超时。请确认对端已允许 TCP 直连且地址可达。",
                    "relay"=>"中继连接超时。请检查所选中继协议和双方的中继权限。",
                    _=>Labels.Event(response.Error)
                }:Labels.Event(response.Ok?"invalid_response":response.Error);
                if(sheet==Sheet.None)Notify(reason,true);else Error(reason);
                Invalidate();
                return;
            }
            Open(Sheet.Catalog,peer);
            offered=items;
            catalogPath=path;
            catalogStale=changed;
            nextCatalogRead=changed?0:clock.Elapsed.TotalSeconds+20;
            if(!changed&&quick&&items is [var only])QuickConnect(peer,only);
            _=RefreshAsync();
        });
    }

    private void StopCatalogRead()
    {
        catalogRead?.Cancel();
        catalogRead?.Dispose();
        catalogRead=null;
    }

    // Coalesce repeated datagrams by ID. Only the selected device can
    // refresh this sheet. A hint alone cannot connect or edit a mapping.
    private void UpdateCatalog(Snapshot previous)
    {
        if(state.Id!=previous.Id||state.Id.Length==0){pendingCatalogs.Clear();return;}
        double now=clock.Elapsed.TotalSeconds;
        foreach(var peer in state.Devices)
        {
            if(!CanReach(peer)||peer.Contact?.Catalog is not { } notice)continue;
            var old=previous.Devices.FirstOrDefault(d=>d.Id==peer.Id);
            if(old==null||old.Contact?.Catalog?.Id==notice.Id)continue;
            Notify(peer.Name+(notice.Change switch {
                "added"=>" 新增了共享服务", "removed"=>" 有服务已停止共享", _=>" 更新了共享服务"
            }));
            // A new share is an invitation to review. Never run QuickConnect
            // or displace a dialog, a camera session or a user's unsaved input.
            if(notice.Change=="removed")pendingCatalogs.Remove(peer.Id);
            else if(notice.Change=="added" && discoveringPeer!=peer.Id &&
                !(sheet==Sheet.Catalog && selected==peer.Id))
                pendingCatalogs[peer.Id]=now+60;
            if(discoveringPeer==peer.Id)pendingChange=true;
            if(selected!=peer.Id||discoveringPeer!=null)continue;
            if(busy&&sheet==Sheet.Connect)continue;
            if(sheet==Sheet.Connect && notice.Change!="added")Open(Sheet.Catalog,peer.Id);
            if(sheet!=Sheet.Catalog)continue;
            StopCatalogRead();
            offered=[];
            catalogStale=true;
            nextCatalogRead=0;
        }
        if(sheet==Sheet.Catalog)pendingCatalogs.Remove(selected);
        if(!busy && sheet==Sheet.None && discoveringPeer==null && now-lastAutomaticCatalog>=2)
        {
            while(pendingCatalogs.Count>0)
            {
                var (id,expires)=pendingCatalogs.First();
                pendingCatalogs.Remove(id);
                if(expires<now || state.Devices.FirstOrDefault(d=>d.Id==id) is not { } target || !CanReach(target))continue;
                Open(Sheet.Catalog,id);
                catalogStale=true;
                nextCatalogRead=0;
                lastAutomaticCatalog=now;
                break;
            }
        }
        if(sheet!=Sheet.Catalog||busy)return;
        var device=Peer;
        if(device==null||!CanReach(device))
        {
            StopCatalogRead();
            offered=[];
            catalogStale=true;
            nextCatalogRead=0;
            return;
        }
        if(state.LinkTo(device).Interrupted && !catalogStale)
        {
            StopCatalogRead();
            offered=[];
            catalogStale=true;
            nextCatalogRead=clock.Elapsed.TotalSeconds+2;
        }
        var oldPeer=previous.Devices.FirstOrDefault(d=>d.Id==selected);
        if(catalogStale && state.LinkTo(device).Connected && oldPeer!=null && !previous.LinkTo(oldPeer).Connected)
            nextCatalogRead=0;
        if(catalogRead!=null||clock.Elapsed.TotalSeconds<nextCatalogRead)return;
        // While visible only: reconcile after packet loss or with older peers.
        catalogRead=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _=RefreshCatalog(selected,catalogRead,catalogRead.Token);
    }

    private async Task RefreshCatalog(string peer,CancellationTokenSource owner,CancellationToken token)
    {
        var reply=await client.SendAsync(new("discover"){Id=peer},token).ConfigureAwait(false);
        var items=ReadOfferings(reply,peer,out var path);
        Ui(()=>{
            if(catalogRead!=owner||sheet!=Sheet.Catalog||selected!=peer)return;
            StopCatalogRead();
            if(client.RequiresLogin){ReturnToLogin(Labels.Event("auth_required"));return;}
            if(items!=null)
            {
                if(!catalogStale&&!items.Select(o=>o.Code).SequenceEqual(offered.Select(o=>o.Code)))
                    Notify(state.NameOf(peer)+" 的共享列表已更新");
                offered=items;
                catalogPath=path;
                catalogStale=false;
                issue=null;
            }
            else
            {
                catalogStale=true;
                offered=[];
                if(!RetryDiscovery(reply.Error))issue=Labels.Event(reply.Ok?"invalid_response":reply.Error);
            }
            nextCatalogRead=items!=null ? clock.Elapsed.TotalSeconds+20 :
                RetryDiscovery(reply.Error)?clock.Elapsed.TotalSeconds+4:double.PositiveInfinity;
            Invalidate();
        });
    }
}
