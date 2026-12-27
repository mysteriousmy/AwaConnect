# Embedded verbatim. PowerShell 2.0 and the built-in firewall COM API work on
# Windows 7 too. No command line fragments are read from the environment.
$ErrorActionPreference = 'Stop'
$tag = 'AwaConnect-' + $env:AWA_FIREWALL_TAG
$op = $env:AWA_FIREWALL_OP
if ($tag -cnotmatch '^AwaConnect-[a-f0-9]{16}$' -or $op -notmatch '^(probe|allow|remove)$') { exit 2 }
# Avoid loading the entire PowerShell Utility module on a cold start.
# Its New-Object command can exceed the probe timeout on ARM64.
$fw = [System.Activator]::CreateInstance([System.Type]::GetTypeFromProgID('HNetCfg.FwPolicy2'))
$active = 0
$current = [int]$fw.CurrentProfileTypes
foreach ($flag in 1,2,4) {
    if (($current -band $flag) -and $fw.FirewallEnabled($flag)) { $active = 1 }
}
$public = $env:AWA_FIREWALL_SCOPE -eq 'public'
$apps = @($env:AWA_FIREWALL_EXE)
if ($env:AWA_FIREWALL_SERVICE -and $env:AWA_FIREWALL_SERVICE -ne $env:AWA_FIREWALL_EXE) {
    $apps += $env:AWA_FIREWALL_SERVICE
}
$owned = @{}
$seen = @{}
foreach ($item in $fw.Rules) {
    if ($item.Name -like "$tag *") {
        $seen[$item.Name] = $true
        if ($item.Grouping -eq $tag -and $item.Description -like "$tag *") {
            if ($owned.ContainsKey($item.Name)) { exit 1 }
            $owned[$item.Name] = $item
        }
    }
}
$exists = [int]($owned.Count -ne 0)
$expected = @{}
$index = 0
foreach ($token in ($env:AWA_FIREWALL_PORTS -split ' ')) {
    if (!$token) { continue }
    if ($token -notmatch '^(udp|tcp)(4|6):([0-9]{4,5})(:discovery|:[0-9.]+:[0-9.]+|:to:[0-9A-Fa-f._]+)?$') { exit 2 }
    $proto = 6
    if ($matches[1] -eq 'udp') { $proto = 17 }
    $v6 = $matches[2] -eq '6'
    $port = [int]$matches[3]
    if ($port -lt 1024 -or $port -gt 65535) { exit 2 }
    $suffix = $matches[4]
    $scope = 'lan'
    $profiles = 3
    $local = '*'
    $remote = '10.0.0.0/8,172.16.0.0/12,192.168.0.0/16'
    if ($v6) { $remote = 'fc00::/7,fe80::/10' }
    if ($suffix -eq ':discovery') {
        $local = '239.255.43.15'
    } elseif ($suffix -and !$suffix.StartsWith(':to:')) {
        $pieces = $suffix -split ':'
        $remote = $pieces[1]
        $local = $pieces[2]
    } elseif ($public) {
        $scope = 'public'
        $profiles = 7
        # Preserve the socket family even for public access.
        $remote = '0.0.0.0/1,128.0.0.0/1'
        if ($v6) { $remote = '::/1,8000::/1' }
    }
    if ($suffix -like ':to:*') {
        $local = [System.Net.IPAddress]::Parse($suffix.Substring(4).Replace('_', ':')).ToString()
        if ($local.Contains(':') -ne $v6) { exit 2 }
    }
    foreach ($app in $apps) {
        if (![System.IO.Path]::IsPathRooted($app)) { exit 2 }
        $index++
        $name = "$tag $index"
        if ($seen.ContainsKey($name) -and !$owned.ContainsKey($name)) { exit 1 }
        $rule = [System.Activator]::CreateInstance([System.Type]::GetTypeFromProgID('HNetCfg.FwRule'))
        $rule.Name = $name
        $rule.Description = "$tag $token $scope"
        $rule.Grouping = $tag
        $rule.Direction = 1
        $rule.ApplicationName = $app
        $rule.Protocol = $proto
        $rule.LocalPorts = [string]$port
        $rule.LocalAddresses = $local
        $rule.RemoteAddresses = $remote
        $rule.Profiles = $profiles
        $rule.Action = 1
        $rule.Enabled = $true
        $expected[$name] = $rule
    }
}
$match = 0
if ($exists -and $owned.Count -eq $expected.Count) {
    $match = 1
    foreach ($name in $expected.Keys) {
        $a = $owned[$name]
        $b = $expected[$name]
        if (!$a -or !$a.Enabled -or $a.Direction -ne 1 -or $a.Action -ne 1 -or
            $a.ApplicationName -ne $b.ApplicationName -or $a.Protocol -ne $b.Protocol -or
            $a.LocalPorts -ne $b.LocalPorts) { $match = 0; break }
        if (!$public -and $a.Description -eq ($b.Description -replace ' lan$', ' public') -and $a.Profiles -eq 7) {
            $match = 2
        } elseif ($a.Description -ne $b.Description -or $a.Profiles -ne $b.Profiles) {
            $match = 0; break
        }
    }
}
if ($op -eq 'probe') {
    [Console]::WriteLine("windows|$current|$active|$exists|$match")
    exit 0
}
if ($op -eq 'allow' -and (!$active -or !$expected.Count)) { exit 1 }
if ($op -eq 'remove' -and !$exists) { exit 1 }
$added = @()
$removed = @()
try {
    foreach ($name in $owned.Keys) {
        $fw.Rules.Remove($name)
        $removed += $name
    }
    if ($op -eq 'allow') {
        foreach ($name in $expected.Keys) {
            $fw.Rules.Add($expected[$name])
            $added += $name
        }
    }
} catch {
    foreach ($name in $added) { $fw.Rules.Remove($name) }
    foreach ($name in $removed) { $fw.Rules.Add($owned[$name]) }
    exit 1
}
[Console]::WriteLine('ok')
