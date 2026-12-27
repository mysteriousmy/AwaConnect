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
foreach ($arch in 'x64','arm64') {
    $base = "AwaConnect-$version-win-$arch"
    Expand-Archive "artifacts/packages/$base.zip" -DestinationPath 'artifacts/stage'
    $source = Resolve-Path "artifacts/stage/$base"
    $out = Resolve-Path "artifacts/extra"
    & $iscc /Qp "/DAppVersion=$version" "/DAppArch=$arch" "/DAppSource=$source" "/O$out" "/F$base-setup" scripts/deploy/windows/setup.iss
    if ($arch -eq 'x64') {
        $dest = Join-Path $env:RUNNER_TEMP 'AwaConnect-smoke'
        $install = Start-Process "$out/$base-setup.exe" -Wait -PassThru -ArgumentList '/verysilent','/norestart',"/dir=$dest"
        if ($install.ExitCode -ne 0) { throw "Installer returned $($install.ExitCode)" }
        foreach ($f in 'AwaConnect.exe','agent\awaconnect.exe','agent\wintun.dll','web\wwwroot\index.html') {
            if ((Get-FileHash "$dest\$f").Hash -ne (Get-FileHash "$source\$f").Hash) { throw "Mismatch in $f" }
        }
        & "$dest\agent\awaconnect.exe" --version
        $uninstall = Start-Process "$dest\unins000.exe" -Wait -PassThru -ArgumentList '/verysilent','/norestart'
        if ($uninstall.ExitCode -ne 0 -or (Test-Path "$dest\agent\awaconnect.exe")) { throw "Uninstall failed" }
    }
}
