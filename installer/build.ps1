# Builds the iTask installers: publishes a self-contained iTask for each architecture, then wraps
# it with Inno Setup. Output: artifacts\iTask-Setup-<version>-<arch>.exe
#
#   .\installer\build.ps1              # x64 and arm64
#   .\installer\build.ps1 -Arch x64    # just one

param(
    [ValidateSet("x64", "arm64")][string[]]$Arch = @("x64", "arm64"),
    [string]$SigningCertificateThumbprint = $env:ITASK_SIGNING_CERT_THUMBPRINT,
    [string]$SignToolPath,
    [switch]$RequireSigning
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root "src\iTask.csproj"

[xml]$csproj = Get-Content $project
$version = @($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
if (-not $version) { throw "No <Version> in $project" }

$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 not found. Install it with: winget install JRSoftware.InnoSetup" }

$publishSigning = @()
$setupSigning = @()
if ($SigningCertificateThumbprint) {
    $thumbprint = ($SigningCertificateThumbprint -replace '\s', '').ToUpperInvariant()
    if ($thumbprint -notmatch '^[0-9A-F]{40}$') { throw 'Expected the certificate store thumbprint (40 hex digits).' }
    $certificate = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.Thumbprint -eq $thumbprint -and $_.HasPrivateKey } | Select-Object -First 1
    if (-not $certificate) { throw 'The selected code-signing certificate and private key are not available in Cert:\CurrentUser\My.' }
    if (-not $SignToolPath) {
        $SignToolPath = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
        if (-not $SignToolPath) {
            $sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
            $SignToolPath = Get-ChildItem -Path "$sdkBin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
                Sort-Object { [version]$_.Directory.Parent.Name } -Descending |
                Select-Object -First 1 -ExpandProperty FullName
        }
    }
    if (-not $SignToolPath -or -not (Test-Path -LiteralPath $SignToolPath -PathType Leaf)) {
        throw 'SignTool was not found. Install the Windows SDK signing tools or pass -SignToolPath.'
    }
    $SignToolPath = (Resolve-Path -LiteralPath $SignToolPath).Path
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try { $signerSha256 = [BitConverter]::ToString($sha256.ComputeHash($certificate.RawData)).Replace('-', '') }
    finally { $sha256.Dispose() }
    $publishSigning = @("-p:UpdateSignerSha256=$signerSha256")
    $signCommand = '/SiTaskRelease=$q{0}$q sign /sha1 {1} /fd SHA256 /tr https://timestamp.digicert.com /td SHA256 $f' -f $SignToolPath, $thumbprint
    $setupSigning = @('/DSignRelease', $signCommand)
}
elseif ($RequireSigning) {
    throw 'A signing certificate thumbprint is required for a signed release.'
}

foreach ($a in $Arch) {
    $publish = Join-Path $root "artifacts\publish\win-$a"
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

    Write-Host "Publishing iTask $version for win-$a..."
    dotnet publish $project -c Release -r "win-$a" --self-contained true -o $publish @publishSigning
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for win-$a" }

    Write-Host "Building installer for $a..."
    & $iscc /Q "/DAppVersion=$version" "/DArch=$a" "/DPublishDir=$publish" @setupSigning (Join-Path $PSScriptRoot "iTask.iss")
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed for $a" }
    if ($setupSigning.Count) {
        $installer = Join-Path $root "artifacts\iTask-Setup-$version-$a.exe"
        $signature = Get-AuthenticodeSignature -LiteralPath $installer
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $thumbprint -or -not $signature.TimeStamperCertificate) {
            throw "Installer signing verification failed for $a. Do not publish this installer."
        }
    }
}

Get-ChildItem (Join-Path $root "artifacts") -Filter "iTask-Setup-*.exe" |
    Select-Object Name, @{ n = "MB"; e = { [math]::Round($_.Length / 1MB, 1) } }
