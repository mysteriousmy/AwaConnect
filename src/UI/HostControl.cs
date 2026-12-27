namespace AwaConnect.UI;

// Local desktop capability only. These operations are not device RPCs.
public enum HostAction
{
    Inspect, Install, InstallNow, Start, Stop, Uninstall,
    LoginOff, LoginAgent, LoginDesktop, ShowPrivate, ShowPublic, AllowPrivate, AllowPublic, RemoveRules
}
public sealed record HostService(bool Supported, bool Installed, bool Running, bool Conflict, bool Outdated, string Name);
public sealed record HostPort(string Protocol, int Family, int Port, string? Source, string? Destination, bool Discovery);
public sealed record HostFirewall(string Manager, string Zone, bool Active, bool Owned, bool Matches, bool Covers,
    bool Public, HostPort[] Ports, string AllowId, string RemoveId)
{
    public bool Supported => Manager is "ufw" or "firewalld" or "nftables" or "windows" or "mac";
    public bool Applicable => Active && Supported && Ports is { Length: > 0 };
}
public sealed record HostSettings(HostService? Service, string? Login, bool DesktopAvailable, HostFirewall? Firewall);
public sealed record HostReply(bool Ok, HostSettings? Data = null, string? Error = null);
