# Isolated smoke test for the actual UPX executable, on both Windows architectures.
param([Parameter(Mandatory)][string]$Binary)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Use the matching Windows runner' }
$exe = (Resolve-Path $Binary).Path
$work = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N')))).FullName
$admin = Get-Random -Minimum 21000 -Maximum 25000
$port = Get-Random -Minimum 25000 -Maximum 30000
$quic = $port + 1
$base = "http://127.0.0.1:$admin"
$headers = @{ 'X-Awa-Admin' = '1'; Origin = $base }
$owner = [guid]::NewGuid().ToString('N')
$personal = [guid]::NewGuid().ToString('N')

function Wait-Site([bool]$setup) {
    for ($i = 0; $i -lt 100; $i++) {
        if ($server.HasExited) { throw "Server exited with code $($server.ExitCode)" }
        try {
            $site = Invoke-RestMethod -NoProxy "$base/api/site" -Headers $headers -TimeoutSec 2
            if ($site.setup -eq $setup) { return $site }
        } catch {}
        Start-Sleep -Milliseconds 200
    }
    throw "Timed out waiting for the administration page, setup=$setup"
}
function Send-Admin([string]$path, [hashtable]$body) {
    $json = $body | ConvertTo-Json -Compress -Depth 6
    Invoke-RestMethod -NoProxy "$base/api/$path" -Headers $headers -ContentType 'application/json' -Method Post -Body $json
}

Push-Location $work
try {
    Get-ChildItem Env:AWA_* | Remove-Item
    & $exe --version
    $env:AWA_ADMIN_PORT = "$admin"
    $env:AWA_QUIC_PORT = "$quic"
    foreach ($phase in 'wizard', 'reopen', 'env') {
        Write-Host "Checking $phase"
        if ($phase -eq 'reopen') {
            $env:AWA_SETUP = 'true'
            $env:AWA_ADMIN_PASSWORD_FILE = "$work\absent"
        }
        if ($phase -eq 'env') {
            $env:AWA_DATA = "$work\another center"
            $env:AWA_HOST = '127.0.0.1'
            $env:AWA_PORT = "$port"
            $env:AWA_ADMIN_PASSWORD_FILE = "$work\input"
            Set-Content -Path $env:AWA_ADMIN_PASSWORD_FILE -Value $owner -Encoding utf8NoBOM
            $env:AWA_PERSONAL_ACCOUNT = 'devices'
            $env:AWA_PERSONAL_PASSWORD = $personal
            & $exe bootstrap
            Remove-Item -LiteralPath "$work\input"
            Remove-Item Env:AWA_PERSONAL_PASSWORD
        }
        $server = Start-Process $exe -PassThru -WorkingDirectory $work -NoNewWindow -RedirectStandardError "$work\$phase.err" -RedirectStandardOutput "$work\$phase.out"
        try {
            if ($phase -eq 'wizard') {
                $null = Wait-Site $true
                $null = Send-Admin 'setup/install' @{
                    title='Test Center'; account='admin'; password=$owner; storage=@{driver='sqlite'}
                    endpoint="https://127.0.0.1:$port"; listen='127.0.0.1'; stunPort=$port; relay=$true
                    personal=@{account='devices'; password=$personal; enabled=$true}
                }
            }
            $site = Wait-Site $false
            if (!$site.passwordEnabled) { throw 'Administrator was not created' }
            if ((Invoke-WebRequest -NoProxy "$base/" -Headers @{Host='other.invalid'} -SkipHttpErrorCheck).StatusCode -ne 403) {
                throw 'Invalid Host was not rejected'
            }
            $session = Send-Admin 'session' @{account='admin'; password=$owner}
            if (!$session.token) { throw 'Login failed' }
            $auth = $headers.Clone()
            $auth.Authorization = "Bearer $($session.token)"
            $state = Invoke-RestMethod -NoProxy "$base/api/state" -Headers $auth
            if ($state.quicPort -ne $quic -or $state.driver -ne 'sqlite') { throw 'Wrong relay port or driver' }
            $card = Invoke-RestMethod -NoProxy "$base/api/connect" -Headers $headers
            if ($card.endpoint -ne "https://127.0.0.1:$port") { throw 'Wrong endpoint' }
            $info = & $exe info | ConvertFrom-Json
            if (!$info.fingerprint -or $info.fingerprint -ne $state.fingerprint) { throw 'Inconsistent center ID' }
            if ($phase -eq 'wizard') {
                $initial = $info.fingerprint
                if (!(Get-Acl -LiteralPath '.\data').AreAccessRulesProtected) { throw 'Directory inherits public rights' }
                $fw = & $exe firewall status --json | ConvertFrom-Json
                if ($fw.manager -ne 'windows' -or $fw.ports.Count) { throw 'Invalid loopback firewall plan' }
            }
            if ($phase -eq 'reopen' -and $info.fingerprint -ne $initial) { throw 'Existing state changed' }
            if ($phase -eq 'env' -and $info.fingerprint -eq $initial) { throw 'State directories were mixed' }
            if ((& $exe health) -ne 'ok') { throw 'TLS probe failed' }
            Write-Host "OK $phase, administrator, personal card, SQLite, TLS 1.3 and QUIC listener"
        } finally {
            if (!$server.HasExited) { $server.Kill($true) }
            $server.WaitForExit()
            $server.Dispose()
            foreach ($file in "$work\$phase.err", "$work\$phase.out") {
                $log = [IO.File]::ReadAllText($file)
                if ($log.Contains($owner) -or $log.Contains($personal)) { throw 'Credentials were logged' }
                if ($file.EndsWith('.err') -and $log) { Write-Host $log }
            }
        }
    }
} finally {
    Pop-Location
    Remove-Item -Recurse -LiteralPath $work -Force
}
