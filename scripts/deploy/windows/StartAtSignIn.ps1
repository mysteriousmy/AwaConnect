# Explicit per-user registration. No stored password or elevation.
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [ValidateSet("Enable", "Disable", "Status")]
    [string] $Action
)
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
if ($env:OS -ne "Windows_NT") { throw "This command requires Windows." }
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$name = "AwaConnect-Agent-$sid"
$agent = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\agent\awaconnect.exe"))
$existing = Get-ScheduledTask -TaskPath "\" -TaskName $name -ErrorAction SilentlyContinue
if ($null -ne $existing -and
    (@($existing.Actions).Count -ne 1 -or $existing.Actions[0].Execute -ne $agent -or
     $existing.Actions[0].Arguments -ne 'run')) {
    throw "A different registration exists. Review the task in Task Scheduler before changing it."
}
switch ($Action) {
    Status {
        if ($null -eq $existing) { "Disabled" } else { $existing.State }
    }
    Enable {
        if (-not (Test-Path -LiteralPath $agent -PathType Leaf)) { throw "Missing agent." }
        if (-not (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'AwaConnect\profile.dpapi') -PathType Leaf)) {
            throw "Initialize your local profile first."
        }
        if ($null -ne $existing) { "Already registered"; return }
        if (-not $PSCmdlet.ShouldProcess($name, "Start AwaConnect at the next sign-in")) { return }
        $start = New-ScheduledTaskAction -Execute $agent -Argument 'run' -WorkingDirectory (Split-Path $agent)
        $user = New-ScheduledTaskPrincipal -UserId $sid -LogonType Interactive -RunLevel Limited
        $trigger = New-ScheduledTaskTrigger -AtLogOn -User $sid
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
        Register-ScheduledTask -TaskName $name -TaskPath "\" -Principal $user -Action $start -Trigger $trigger -Settings $settings -Description 'Run my local AwaConnect agent after sign-in.'
    }
    Disable {
        if ($null -ne $existing -and $PSCmdlet.ShouldProcess($name, "Remove sign-in registration")) {
            Unregister-ScheduledTask -TaskPath "\" -TaskName $name -Confirm:$false
        }
    }
}
