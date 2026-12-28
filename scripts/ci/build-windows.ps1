# Build with the Windows SDK that ships on the hosted runner. The Linux
# assembly job performs UPX round-trip checks on both outputs before packaging.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location "$PSScriptRoot/../.."
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install the x64 VC++ build tools and Windows SDK' }
Import-Module "$vs\Common7\Tools\Microsoft.VisualStudio.DevShell.dll"
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=amd64 -host_arch=amd64'
$env:RUSTUP_TOOLCHAIN = 'nightly-2026-12-23'
rustup toolchain install $env:RUSTUP_TOOLCHAIN --profile minimal --component rust-src
$env:CARGO_PROFILE_RELEASE_PANIC = 'abort'
$env:AWS_LC_SYS_EFFECTIVE_TARGET = 'x86_64-pc-windows-msvc'
$env:AWS_LC_SYS_USE_SYSTEM = '0'
$env:CC_x86_64_win7_windows_msvc = 'clang-cl'
$env:CXX_x86_64_win7_windows_msvc = 'clang-cl'
$env:AR_x86_64_win7_windows_msvc = 'llvm-lib'
$env:CFLAGS_x86_64_win7_windows_msvc = '/D_WIN32_WINNT=0x0601 /DWINVER=0x0601'
$env:CARGO_TARGET_X86_64_WIN7_WINDOWS_MSVC_LINKER = 'lld-link'
$env:CARGO_ENCODED_RUSTFLAGS = @('-Ctarget-feature=+crt-static', "--remap-path-prefix=$PWD=/_/src",
    "--remap-path-prefix=$HOME=/_/home") -join [char]31
cargo build --target x86_64-win7-windows-msvc -Z build-std=std,panic_abort --locked --release --lib
$archive = (Resolve-Path 'target/x86_64-win7-windows-msvc/release/awaconnect_core.lib').Path
$options = @('-c','Release','-p:RuntimeIdentifier=win-x64','-p:UseAwaWin7=true',
    '-p:NativeDebugSymbols=false','-p:CopyOutputSymbolsToPublishDirectory=false',
    '-p:IlcUseEnvironmentalTools=true','-p:CppLinker=lld-link','-p:ControlFlowGuard=None',
    '-p:AwaWindowsUpx=false','-p:RestoreLockedMode=true')
dotnet publish src/Agent @options "-p:RustArchive=$archive" -o artifacts/win-x64/agent
dotnet publish src/Desktop @options -o artifacts/win-x64/desktop
$output = 'artifacts/drop/win-x64'
foreach ($file in 'agent/awaconnect.exe', 'desktop/AwaConnect.exe') {
    $dest = Join-Path $output $file
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    Copy-Item "artifacts/win-x64/$file" $dest
    & $dest --version
}
Copy-Item -Recurse 'artifacts/win-x64/desktop/fonts' "$output/desktop"

# Exercise the desktop transport from an isolated portable installation.
$test = Join-Path ([IO.Path]::GetTempPath()) ("AwaConnect IPC " + [guid]::NewGuid())
$profileDir = Join-Path $test 'fresh profile'
dotnet build tests/windows/Startup.csproj -c Release -p:RestoreLockedMode=true -o $test
Copy-Item -Recurse "$output/agent" "$test/agent"
try {
    dotnet "$test/Startup.dll" $profileDir
}
finally {
    if (Test-Path "$profileDir/ipc.dpapi") {
        & "$test/agent/awaconnect.exe" --data $profileDir --json stop | Out-Null
    }
}
