param(
    [string]$IsccPath = "",
    [string]$Version = "1.9.1"
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Version must be major.minor.patch.' }
$repo = Split-Path $PSScriptRoot -Parent
$artifacts = Join-Path $repo 'artifacts'
$publish = Join-Path $artifacts "publish-$Version-win-x64-$([Guid]::NewGuid().ToString('N'))"
if (!$IsccPath) {
    $candidates = @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    )
    $IsccPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (!$IsccPath) { throw 'Install Inno Setup 6 or pass -IsccPath.' }
New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
dotnet publish "$repo\src\WinCal\WinCal.csproj" -c Release -r win-x64 --self-contained true -p:Version=$Version -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $publish
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
$bootstrapper = Join-Path $artifacts 'MicrosoftEdgeWebview2Setup.exe'
Invoke-WebRequest 'https://go.microsoft.com/fwlink/p/?LinkId=2124703' -OutFile $bootstrapper
$signature = Get-AuthenticodeSignature -LiteralPath $bootstrapper
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
    throw 'WebView2 bootstrapper must have a valid Microsoft signature.'
}
& $IsccPath "/DAppVersion=$Version" "/DPublishDir=$publish" "/DArtifactsDir=$artifacts" "$PSScriptRoot\installer\WinCal.iss"
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed.' }
$installer = Join-Path $artifacts "WinCal-$Version-win-x64-Setup.exe"
$hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $(Split-Path $installer -Leaf)" | Set-Content -LiteralPath "$installer.sha256" -Encoding ascii
Write-Host "Installer: $installer"
