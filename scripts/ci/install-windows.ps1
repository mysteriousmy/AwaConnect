$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location "$PSScriptRoot/../.."
# Conditional groups (for example Android output paths) have no Version.
# Enumerating .PropertyGroup.Version would interpolate their nulls as spaces.
$version = (Select-Xml -Path Directory.Build.props -XPath '/Project/PropertyGroup/Version').Node.InnerText
if ($version -isnot [string] -or $version -notmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z') {
    throw 'Expected one stable package version in Directory.Build.props'
}
$iscc = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
if (!(Test-Path $iscc)) { $iscc = (Get-Command ISCC.exe).Source }
New-Item -ItemType Directory -Force artifacts/extra | Out-Null

function Test-DesktopStartup([string] $Folder) {
    $agent = Join-Path $Folder 'agent\awaconnect.exe'
    $profileDir = Join-Path $env:RUNNER_TEMP ("AwaConnect cold start " + [guid]::NewGuid())
    $ipc = Join-Path $profileDir 'ipc.dpapi'
    $ui = $null
    try {
        # No --agent override, pre-existing identity, or explicit CLI start.
        $ui = Start-Process (Join-Path $Folder 'AwaConnect.exe') -PassThru -WorkingDirectory $env:RUNNER_TEMP `
            -ArgumentList '--software','--data',('"{0}"' -f $profileDir)
        for ($n = 0; $n -lt 80 -and !(Test-Path $ipc) -and !$ui.HasExited; $n++) {
            Start-Sleep -Milliseconds 250
        }
        if ($ui.HasExited -or !(Test-Path $ipc)) { throw "Desktop did not start its agent in $Folder" }
        & $agent --data $profileDir --json status | Out-Null
        $identity = (Get-FileHash $ipc).Hash
        if (!$ui.CloseMainWindow() -or !$ui.WaitForExit(5000)) { $ui.Kill(); $ui.WaitForExit() }
        & $agent --data $profileDir --json status | Out-Null
        if ((Get-FileHash $ipc).Hash -ne $identity) { throw 'Closing the window replaced the running agent' }
    }
    finally {
        if ($ui -and !$ui.HasExited) { $ui.Kill(); $ui.WaitForExit() }
        if (Test-Path $ipc) {
            & $agent --data $profileDir stop | Out-Null
            for ($n = 0; $n -lt 40 -and (Test-Path $ipc); $n++) { Start-Sleep -Milliseconds 100 }
        }
        if (Test-Path $profileDir) { Remove-Item -LiteralPath $profileDir -Recurse -Force }
    }
}

foreach ($arch in 'x64','arm64') {
    $base = "AwaConnect-$version-win-$arch"
    Expand-Archive "artifacts/packages/$base.zip" -DestinationPath "artifacts/stage/$base"
    $source = Resolve-Path "artifacts/stage/$base"
    $out = Resolve-Path "artifacts/extra"
    & $iscc /Qp "/DAppVersion=$version" "/DAppArch=$arch" "/DAppSource=$source" "/O$out" "/F$base-setup" scripts/deploy/windows/setup.iss
    if ($arch -eq 'x64') {
        Test-DesktopStartup $source
        $dest = Join-Path $env:RUNNER_TEMP 'AwaConnect-smoke'
        $install = Start-Process "$out/$base-setup.exe" -Wait -PassThru -ArgumentList '/verysilent','/norestart',"/dir=$dest"
        if ($install.ExitCode -ne 0) { throw "Installer returned $($install.ExitCode)" }
        foreach ($f in 'AwaConnect.exe','agent\awaconnect.exe','agent\wintun.dll','web\wwwroot\index.html') {
            if ((Get-FileHash "$dest\$f").Hash -ne (Get-FileHash "$source\$f").Hash) { throw "Mismatch in $f" }
        }
        & "$dest\agent\awaconnect.exe" --version
        Test-DesktopStartup $dest
        $uninstall = Start-Process "$dest\unins000.exe" -Wait -PassThru -ArgumentList '/verysilent','/norestart'
        if ($uninstall.ExitCode -ne 0 -or (Test-Path "$dest\agent\awaconnect.exe")) { throw "Uninstall failed" }
    }
}
