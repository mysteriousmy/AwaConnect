namespace AwaConnect.Lab;

// This case always runs under Isolated(). Every address, next hop and echo
// service lives in a private network namespace. No upstream route is needed.
internal static partial class Lab
{
    private static void MultiSubnet()
    {
        using var scope = new Scope();
        var center = scope.Own(new Cluster(host: CenterIp));
        var (gp, gateway) = VirtualNode(scope, center, 1);
        var (cp, client) = VirtualNode(scope, center, 2);
        center.Trust(gateway, client);
        int via=Machine(scope), server=Machine(scope), other=Machine(scope);
        const string gatewayLan="172.18.40.2", hop="172.18.40.1";
        const string joined="172.29.12.0/23", third="172.29.16.0/24", single="172.29.19.25/32";
        Wire(gp,"inside",via,"tohub",gatewayLan,hop);
        Wire(via,"tostore",server,"edge","172.29.12.1","172.29.12.25");
        Wire(cp,"nearby",other,"other","172.29.16.5","172.29.16.25");
        Ip(server,"route","add","default","via","172.29.12.1");
        Forward(gp);
        Forward(via);
        foreach(int suffix in new[]{13,16,19}) {
            Ip(via,"addr","add",$"172.29.{suffix}.1/24","dev","tostore");
            Ip(server,"addr","add",$"172.29.{suffix}.25/24","dev","edge");
        }
        foreach(int suffix in new[]{12,16,19})
            Ip(gp,"route","add",$"172.29.{suffix}.0/24","via",hop);
        var grant=gateway.Call("publishMesh",new {
            name="Storage", allow=new[]{client.Id}, subnet=third, routing=new{ routes=new[]{single,joined,third} }
        });
        var id=grant.Id();
        JsonNode Review()=>gateway.Call("networkPlan",new{id});
        Check(Review().S("gatewayError")=="gateway_unavailable","An uncovered half must never use the default route");
        Ip(gp,"route","add","172.29.13.0/24","via",hop);
        var plan=Review();
        var virtualIp=plan.At("plan").At("network").S("client");
        Check(plan.At("uplinks").A(id).Length==4);
        var saved=AdapterCommand(gateway,plan);
        Ip(gp,"route","replace","172.29.13.0/24","via","172.18.40.4");
        using(Inside(gp)) Check(Command(saved,ok:false,timeout:5).Code!=0,"A changed next hop must invalidate approval");
        Ip(gp,"route","replace","172.29.13.0/24","via",hop);
        var host=Adapter(scope,gp,gateway,id);
        JsonNode Accept() => client.Call("connect",new{code=client.Discover(gateway).Single()["code"]});
        var received=Accept();
        string localId=received.Id();
        Check(received["alias"]==null && received.At("aliases").S(third)=="10.230.16.0/24");
        var guest=Adapter(scope,cp,client,localId);
        void Ready() => Until(()=>gateway.Sessions.Count(s=>s.S("protocol")=="ip")==1);
        Ready();
        Check(AdapterCount(gp)==1 && AdapterCount(cp)==1);
        Check(HasRoute(cp,"172.29.16.25","nearby") && !HasRoute(cp,"172.29.19.26",Nic(localId)));
        foreach(string target in new[]{"172.29.12.25","172.29.13.25","10.230.16.25","172.29.19.25"}) Ping(cp,target);
        // Confirm the source seen at the destination, independently of routing tables.
        void Source(string expected) {
            Socket Listen() {
                using var _=Inside(server);
                var listener=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
                listener.Bind(new IPEndPoint(IPAddress.Parse("172.29.16.25"),0));
                listener.Timeout(3);
                return listener;
            }
            using var sink=Listen();
            using var clientNetwork=Inside(cp);
            using var source=Udp("10.230.16.25:"+((IPEndPoint)sink.LocalEndPoint!).Port);
            source.Send("ok"u8);
            EndPoint remote=new IPEndPoint(IPAddress.Any,0);
            Check(sink.ReceiveFrom(new byte[16],ref remote)==2 && ((IPEndPoint)remote).Address.ToString()==expected,
                "Wrong source address on LAN");
            sink.SendTo("ack"u8,remote);
            Check(source.Receive(new byte[16])==3);
        }
        Source(gatewayLan);
        InNet(cp,["ping","-c","1","-W","2","-M","dont","-s","3500","10.230.16.25"]);
        Ip(via,"link","set","tostore","mtu","1280");
        var oversized=InNet(cp,["ping","-c","1","-W","1","-M","do","-s","1350","10.230.16.25"],ok:false);
        Check(oversized.Code!=0 && InNet(cp,["ip","route","get","10.230.16.25"]).Text.Contains("mtu 1280"),
            "Translated ICMP must update PMTU on the alias");
        InNet(cp,["ping","-c","1","-W","1","-M","do","-s","1252","10.230.16.25"]);
        Ip(via,"link","set","tostore","mtu","1500");
        Check(gateway.Error("updateLan",new{id,subnet=joined,routing=new{routes=new[]{"172.29.12.25/32"}}})=="subnet_overlap");
        host.Alive(); guest.Alive();
        string[] keep=[third,single];
        void Change(bool inbound,string policy,string[] routes) {
            gateway.Call("updateLan",new{id,routing=new{routes,preserveSource=true,allowInbound=inbound,protocols=policy}});
            Stopped(host);
            var newShare=client.Discover(gateway).Single();
            Stopped(guest);
            Check(!HasRoute(cp,"172.29.12.25",Nic(localId)));
            host=Adapter(scope,gp,gateway,id);
            var access=client.Call("connect",new{code=newShare["code"]});
            Check(access.Id()==localId);
            if(routes.Contains(third))Check(access.S("alias")=="10.230.16.0/24","Alias must survive a reordering");
            guest=Adapter(scope,cp,client,localId);
            Ready();
        }
        Change(false,"standard",keep);
        Check(InNet(cp,["ping","-c","1","-W","1","10.230.16.25"],ok:false).Code!=0,"Missing return route must not fall back to NAT");
        Ip(via,"route","add",virtualIp+"/32","via",gatewayLan);
        Source(virtualIp);
        Check(InNet(server,["ping","-I","172.29.16.25","-c","1","-W","1",virtualIp],ok:false).Code!=0,"Unsolicited reverse flow");
        Change(true,"standard",keep);
        InNet(server,["ping","-I","172.29.16.25","-c","1","-W","1",virtualIp]);
        Change(false,"1,253",[single]);
        Ping(cp,"172.29.19.25");
        ExperimentalProtocol(cp,server,virtualIp,all:false);
        // Exercise the actual API, catalog, adapter argv and kernel rules at
        // the documented maximum, including a more-specific LAN grant.
        string[] many = [single, .. Enumerable.Range(25,63).Select(i=>$"172.29.12.{i}/32")];
        Change(false,"all",many);
        Check(Review().At("uplinks").A(id).Length==64);
        Check(AdapterCount(gp)==1 && AdapterCount(cp)==1);
        Ping(cp,"172.29.12.25");
        Ping(cp,"172.29.19.25");
        ExperimentalProtocol(cp,server,virtualIp,all:true);
        string[] overflow = [.. many, "172.29.12.98/32"];
        Check(gateway.Error("updateLan",new{id,routing=new{routes=overflow}})=="too_many_subnets");
        host.Alive(); guest.Alive();
        Check(!HasRoute(cp,"172.29.12.98",Nic(localId)));
        Console.WriteLine("One TUN and IP session, up to 64 subnets, split routes, selected alias, withdrawal, native /32, reverse consent, PMTU, fragmentation and protocol selection passed.");
    }

    [LibraryImport("libc",EntryPoint="socket",SetLastError=true)]
    private static partial int LabProtocolSocket(int family,int type,int protocol);

    private static void ExperimentalProtocol(int client,int server,string virtualIp,bool all)
    {
        // Two IANA experimentation protocol numbers on the isolated test pair.
        // The kernel supplies the IP headers. Assert delivery and denial separately.
        foreach(int number in new[]{253,254}){
            Socket Endpoint(int pid,string ip) {
                using var _=Inside(pid);
                // Linux AF_INET, SOCK_RAW | SOCK_CLOEXEC. The managed
                // ProtocolType enumeration has no experiment number.
                int fd=LabProtocolSocket(2,3|0x80000,number);
                Check(fd>=0,"No test socket in the isolated namespace");
                var socket=new Socket(new SafeSocketHandle(fd,ownsHandle:true));
                socket.Bind(new IPEndPoint(IPAddress.Parse(ip),0));
                return socket;
            }
            using var origin=Endpoint(client,virtualIp);
            using var target=Endpoint(server,"172.29.19.25");
            origin.SendTo("local test"u8,target.LocalEndPoint!);
            bool arrived=target.Poll(750_000,SelectMode.SelectRead);
            Check(arrived==(all || number==253),"Protocol list was not enforced");
            if(!arrived)continue;
            byte[] buf=new byte[128];
            Check(target.Receive(buf)==30 && buf[9]==number && buf.AsSpan(20,10).SequenceEqual("local test"u8));
            target.SendTo("reply"u8,origin.LocalEndPoint!);
            Check(origin.Poll(750_000,SelectMode.SelectRead) && origin.Receive(buf)==25);
        }
    }
}
