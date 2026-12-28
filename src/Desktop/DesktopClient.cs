using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwaConnect.UI;

namespace AwaConnect.Desktop;

internal sealed class DesktopClient(string directory, string? agentOverride) : LocalClient(directory)
{
    private string? bundled = FindAgent();
    private string? Agent => agentOverride ?? (bundled ??= FindAgent());
    private volatile string? startError;
    public override bool CanStart => File.Exists(Agent);
    protected override string UnavailableError =>
        !CanStart ? "agent_missing" : startError ?? base.UnavailableError;
    protected override string StatusTimeoutError => UnavailableError;

    protected override void HandleSession(Request command, ControlResponse response)
    {
        // Keep a useful startup error across background polls, but never
        // reuse it after a successful connection (including a manual start).
        if (response.Ok) startError = null;
    }

    public static string? DefaultDirectory()
    {
        // Match store::default_path in the Agent. Never use the launch
        // directory as an implicit profile, even for an empty variable.
        static string? Absolute(string name) =>
            Environment.GetEnvironmentVariable(name) is { } path && Path.IsPathFullyQualified(path)
                ? path : null;

        if (OperatingSystem.IsWindows())
            return Absolute("LOCALAPPDATA") is { } local ? Path.Combine(local, "AwaConnect") : null;
        if (OperatingSystem.IsLinux() && Absolute("XDG_STATE_HOME") is { } state)
            return Path.Combine(state, "awaconnect");
        if (Absolute("HOME") is not { } user) return null;
        return OperatingSystem.IsMacOS()
            ? Path.Combine(user, "Library", "Application Support", "AwaConnect")
            : Path.Combine(user, ".local", "state", "awaconnect");
    }

    public static string? FindAgent()
    {
        var name = OperatingSystem.IsWindows() ? "awaconnect.exe" : "awaconnect";
        var directory = AppContext.BaseDirectory;
        if (OperatingSystem.IsMacOS() && InAppBundle)
            return Path.GetFullPath(Path.Combine(directory, "..", "Helpers", name));
        var bundled = Path.Combine(directory, "agent", name);
        if (File.Exists(bundled)) return bundled;
        // Only the old split layout and the SDK's staging tree put the UI
        // in desktop/. A standalone exe in Downloads must not run ../agent.
        if (!Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)).Equals("desktop",
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || !File.Exists(Path.Combine(directory, "fonts", "Console.otf")))
            return null;
        var legacy = Path.GetFullPath(Path.Combine(directory, "..", "agent", name));
        return File.Exists(legacy) ? legacy : null;
    }

    private static bool InAppBundle =>
        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).EndsWith(".app/Contents/MacOS", StringComparison.Ordinal);

    public static string FontDirectory => OperatingSystem.IsMacOS() && InAppBundle
        ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "fonts"))
        : Path.Combine(AppContext.BaseDirectory, "fonts");

    public override async Task<string?> StartAdapterAsync(AdapterRequest launch,CancellationToken cancel)
    {
        // Never elevate the configurable --agent path or execute a command
        // supplied by a service. Only our adjacent helper and reviewed flags.
        var helper=FindAgent();
        if(!ValidAdapter(launch)||helper==null||Agent!=helper)return "adapter_denied";
        ProcessStartInfo start;
        if(OperatingSystem.IsWindows())
        {
            if(!File.Exists(Path.Combine(Path.GetDirectoryName(helper)!,"wintun.dll")))return "driver_missing";
            start=new(helper){UseShellExecute=true,Verb="runas",WindowStyle=ProcessWindowStyle.Hidden};
        }
        else if(OperatingSystem.IsMacOS())
        {
            // Arguments pass through argv. AppleScript quotes each value
            // separately for its do-shell-script boundary.
            start=new("/usr/bin/osascript"){InheritedHandles=[],StartDetached=true};
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add("""
                on run argv
                    set cmd to ""
                    repeat with part in argv
                        set cmd to cmd & " " & quoted form of (contents of part)
                    end repeat
                    do shell script cmd & " </dev/null >/dev/null 2>&1 &" with administrator privileges
                end run
                """);
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(helper);
        }
        else if(OperatingSystem.IsLinux())
        {
            start=new("/usr/bin/pkexec"){InheritedHandles=[],StartDetached=true};
            start.ArgumentList.Add(helper);
        }
        else return "adapter_unavailable";
        foreach(var arg in launch.Args)start.ArgumentList.Add(arg);
        if(launch.Plan is { Publish:false, Network.Kind:"exit" })
        {
            if(!OperatingSystem.IsLinux() || launch.ExitUid is not { } uid || uid==UserId())return "exit_uid_required";
            start.ArgumentList.Add("--exit-uid");
            start.ArgumentList.Add(uid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        try
        {
            using var proc=await Task.Run(()=>Process.Start(start),cancel).ConfigureAwait(false);
            if(proc==null)return "adapter_denied";
            return await WaitForAdapterAsync(launch,cancel,()=>
                proc.HasExited&&(!OperatingSystem.IsMacOS()||proc.ExitCode!=0)).ConfigureAwait(false);
        }
        catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or IOException
            or InvalidOperationException or UnauthorizedAccessException){return "adapter_denied";}
    }

    public override bool CanManageHost => bundled != null && (agentOverride == null || agentOverride == bundled);

    private ProcessStartInfo Cli(string binary, params string[] arguments)
    {
        var launch = new ProcessStartInfo(binary)
        {
            InheritedHandles = [], StartDetached = true, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(binary)!
        };
        launch.ArgumentList.Add("--data");
        launch.ArgumentList.Add(DirectoryPath);
        launch.ArgumentList.Add("--json");
        foreach (var arg in arguments) launch.ArgumentList.Add(arg);
        return launch;
    }

    public override async Task<HostReply> HostAsync(HostAction action, string? approval, CancellationToken cancel)
    {
        // Never elevate a configurable --agent executable. Only a fixed local
        // command and (for a rule change) an exact digest go to the CLI.
        var binary = Agent;
        if (binary == null || binary != FindAgent()) return new(false, Error:"not_supported");
        bool change = action is not (HostAction.Inspect or HostAction.ShowPublic or HostAction.ShowPrivate);
        if (action is HostAction.AllowPrivate or HostAction.AllowPublic or HostAction.RemoveRules
            && (approval?.Length != 24 || !approval.All(char.IsAsciiHexDigit)))
            return new(false, Error:"firewall_changed");
        string[] arguments = action switch
        {
            HostAction.Inspect => ["system"],
            HostAction.Install => ["service", "install", "--yes"],
            HostAction.InstallNow => ["service", "install", "--now", "--yes"],
            HostAction.Start => ["service", "start", "--yes"],
            HostAction.Stop => ["service", "stop", "--yes"],
            HostAction.Uninstall => ["service", "uninstall", "--yes"],
            HostAction.LoginOff => ["autostart", "disable"],
            HostAction.LoginAgent => ["autostart", "enable"],
            HostAction.LoginDesktop => ["autostart", "enable", "--desktop"],
            HostAction.ShowPrivate => ["firewall", "status"],
            HostAction.ShowPublic => ["firewall", "status", "--public"],
            HostAction.AllowPrivate => ["firewall", "allow", "--approve", approval!],
            HostAction.AllowPublic => ["firewall", "allow", "--public", "--approve", approval!],
            HostAction.RemoveRules => ["firewall", "remove", "--approve", approval!],
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        var launch = Cli(binary, arguments);
        launch.RedirectStandardOutput = launch.RedirectStandardError = true;
        launch.StandardOutputEncoding = launch.StandardErrorEncoding = Encoding.UTF8;
        try
        {
            cancel.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(14));
            // Inspection can be interrupted. Do not kill an approved UAC or
            // Polkit transaction midway if the window closes.
            var output = await Task.Run(() => Process.RunAndCaptureTextAsync(launch,
                change ? CancellationToken.None : timeout.Token), cancel).ConfigureAwait(false);
            var raw = output.ExitStatus.ExitCode == 0 ? output.StandardOutput : output.StandardError;
            if (!output.ExitStatus.Canceled && raw.Length is > 0 and <= 65536)
                return JsonSerializer.Deserialize(raw, HostJson.Default.HostReply) ?? new(false, Error:"invalid_response");
        }
        catch (OperationCanceledException) { return new(false, Error:"host_timeout"); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException
            or JsonException or UnauthorizedAccessException or NotSupportedException) { }
        return new(false, Error:"system_command_failed");
    }

    public override async Task<bool> StartAsync(CancellationToken cancel)
    {
        startError = null;
        var binary = Agent;
        if (!File.Exists(binary)) return false;
        var name = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "Mac" : "Linux";
        if (binary == FindAgent())
        {
            // A busy first launch or another window racing for the service lock
            // gets one retry. The CLI owns the lock and checks service registration.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(14));
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var launch = Cli(binary, "start", "--name", name);
                    // Don't capture "start": on Windows its long-lived child can
                    // keep a pipe open after the CLI has finished. Readiness is
                    // always verified over the authenticated local channel.
                    var exit = await Task.Run(() => Process.RunAsync(launch, timeout.Token), timeout.Token)
                        .ConfigureAwait(false);
                    if (exit.Canceled) break;
                    if (exit.ExitCode != 0 && (await HostAsync(HostAction.Inspect, null, timeout.Token)
                        .ConfigureAwait(false)).Data?.Service is { Installed: true, Running: false })
                    {
                        startError = "service_stopped";
                        return false;
                    }
                }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { break; }
                catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode is 5 or 13 or 740 or 1260)
                {
                    startError = "agent_blocked";
                    return false;
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException
                    or InvalidOperationException or NotSupportedException or UnauthorizedAccessException) { }
                if (timeout.IsCancellationRequested) break;
                var ready = await GetStatusAsync(timeout.Token).ConfigureAwait(false);
                if (ready.Ok) return true;
                if (ready.Error != "agent_unavailable") return false;
                if (attempt == 0) await Task.Delay(500, cancel).ConfigureAwait(false);
            }
            cancel.ThrowIfCancellationRequested();
            startError = timeout.IsCancellationRequested ? "agent_start_timeout" : "agent_start_failed";
            return false;
        }
        if (agentOverride == null) return false;
        // Explicit developer overrides can be a foreground-only executable.
        var command = new ProcessStartInfo(binary) { InheritedHandles = [], StartDetached = true, CreateNoWindow = true };
        foreach (var part in new[] {"run", "--data", DirectoryPath, "--init-name", name})
            command.ArgumentList.Add(part);
        try
        {
            using var process = Process.Start(command)!;
            for (var i = 0; i < 24 && !process.HasExited; i++)
            {
                await Task.Delay(100, cancel);
                if (File.Exists(IpcPath) && (await GetStatusAsync(cancel)).Ok) return true;
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException
            or NotSupportedException or UnauthorizedAccessException) { }
        startError = "agent_start_failed";
        return false;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, MaxDepth = 12, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(HostReply))]
internal sealed partial class HostJson : JsonSerializerContext;
