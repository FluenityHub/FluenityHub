[CmdletBinding()]
param(
    [string]$Version = "1.3.2",
    [switch]$SkipPortable,
    [switch]$SkipMsix
)

$ErrorActionPreference = "Stop"

function Invoke-DotNet {
    param([Parameter(ValueFromRemainingArguments)][string[]]$Arguments)

    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Get-PlainTextPassword {
    param([Security.SecureString]$SecurePassword)

    return [Net.NetworkCredential]::new([string]::Empty, $SecurePassword).Password
}

$repositoryRoot = Split-Path $PSScriptRoot -Parent
$projectPath = Join-Path $repositoryRoot "FluenityHub.WinUIHost\FluenityHub.WinUIHost.csproj"
$manifestPath = Join-Path $repositoryRoot "FluenityHub.WinUIHost\Package.appxmanifest"
$workRoot = Join-Path $repositoryRoot ".release-tools"
$releaseRoot = Join-Path $repositoryRoot "artifacts\release\$Version"
$tempRoot = Join-Path $workRoot "temp"
$certificateRoot = Join-Path $workRoot "signing"
$pfxPath = Join-Path $certificateRoot "FluenityHub-SelfSigned.pfx"
$cerPath = Join-Path $certificateRoot "FluenityHub-SelfSigned.cer"
$passwordPath = Join-Path $certificateRoot "certificate-password.clixml"
$expectedSignerThumbprint = "558FB5141132961BA736D06F660421455A89358F"
$useCertificateStore = $false

$manifest = [xml](Get-Content -LiteralPath $manifestPath -Raw)
$manifestVersion = $manifest.Package.Identity.Version
if ($manifestVersion -ne "$Version.0") {
    throw "Package.appxmanifest is version $manifestVersion, but the release script was given $Version."
}
if ($manifest.Package.Identity.Publisher -ne "CN=FluenityHub") {
    throw "Package.appxmanifest publisher must be CN=FluenityHub."
}

if (-not $SkipMsix) {
    if (-not (Test-Path -LiteralPath $cerPath)) {
        throw "The original 1.0.0 public certificate must be restored. No replacement certificate will be created."
    }
    $publicCertificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($cerPath)
    try {
        if ($publicCertificate.Thumbprint -ne $expectedSignerThumbprint) {
            throw "MSIX signing requires the exact 1.0.0 certificate: $expectedSignerThumbprint."
        }
    }
    finally {
        $publicCertificate.Dispose()
    }
    $storeCertificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$expectedSignerThumbprint" -ErrorAction SilentlyContinue
    if ($null -ne $storeCertificate) {
        try { $useCertificateStore = $storeCertificate.HasPrivateKey }
        finally { $storeCertificate.Dispose() }
    }
    if (-not $useCertificateStore) {
        foreach ($signingFile in @($pfxPath, $passwordPath)) {
            if (-not (Test-Path -LiteralPath $signingFile)) {
                throw "Restore the original 1.0.0 private key in the Personal certificate store or its protected PFX backup. No replacement certificate will be created."
            }
        }
        $protectedPassword = Import-Clixml -LiteralPath $passwordPath
        $plainPassword = Get-PlainTextPassword $protectedPassword
        $signingCertificate = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12FromFile(
            $pfxPath, $plainPassword, [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
        try {
            if (-not $signingCertificate.HasPrivateKey -or $signingCertificate.Thumbprint -ne $expectedSignerThumbprint) {
                throw "The PFX must contain the original 1.0.0 signing private key."
            }
        }
        finally {
            $signingCertificate.Dispose()
            $plainPassword = $null
        }
    }
}

foreach ($directory in @($workRoot, $tempRoot, $certificateRoot, $releaseRoot)) {
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
}

$env:DOTNET_CLI_HOME = Join-Path $workRoot "dotnet-home"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
if ([string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
    $env:NUGET_PACKAGES = Join-Path $workRoot "nuget-packages"
}
$env:NUGET_HTTP_CACHE_PATH = Join-Path $workRoot "nuget-http-cache"
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $workRoot "nuget-plugin-cache"
$env:TEMP = $tempRoot
$env:TMP = $tempRoot

Push-Location $repositoryRoot
try {
    Invoke-DotNet -Arguments @(
        "restore",
        $projectPath,
        "-r", "win-x64",
        "-p:Platform=x64",
        "-p:Configuration=Release",
        "-p:PublishReadyToRun=false")

    if (-not $SkipPortable) {
        $portableRoot = Join-Path $workRoot "portable\$Version"
        if (Test-Path $portableRoot) {
            Remove-Item -LiteralPath $portableRoot -Recurse -Force
        }
        New-Item -ItemType Directory -Path $portableRoot -Force | Out-Null

        Invoke-DotNet -Arguments @(
            "publish",
            $projectPath,
            "-t:Rebuild",
            "-c", "Release",
            "-r", "win-x64",
            "-p:Platform=x64",
            "-p:PublishDir=$portableRoot",
            "-p:PublishReadyToRun=false",
            "-p:DebugSymbols=false",
            "-p:DebugType=None",
            "--no-restore")

        $portableExe = Join-Path $portableRoot "FluenityHub.exe"
        if (-not (Test-Path $portableExe)) {
            throw "The portable publish did not produce FluenityHub.exe."
        }

        Copy-Item -LiteralPath (Join-Path $repositoryRoot "README.md") -Destination $portableRoot -Force
        Copy-Item -LiteralPath (Join-Path $repositoryRoot "PRIVACY.md") -Destination $portableRoot -Force
        Copy-Item -LiteralPath (Join-Path $repositoryRoot "LICENSE") -Destination $portableRoot -Force

        $portableArchive = Join-Path $releaseRoot "FluenityHub-$Version-win-x64-portable.zip"
        if (Test-Path $portableArchive) {
            Remove-Item -LiteralPath $portableArchive -Force
        }
        Compress-Archive -Path (Join-Path $portableRoot "*") -DestinationPath $portableArchive -CompressionLevel Optimal
    }

    if (-not $SkipMsix) {
        $packageRoot = Join-Path $workRoot "msix\$Version"
        if (Test-Path $packageRoot) {
            Remove-Item -LiteralPath $packageRoot -Recurse -Force
        }
        New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null

        Invoke-DotNet -Arguments @(
            "build",
            $projectPath,
            "-t:Rebuild",
            "-c", "Release",
            "-p:Platform=x64",
            "-p:RuntimeIdentifier=win-x64",
            "-p:GenerateAppxPackageOnBuild=true",
            "-p:AppxPackageSigningEnabled=false",
            "-p:AppxBundle=Never",
            "-p:UapAppxPackageBuildMode=SideloadOnly",
            "-p:AppxSymbolPackageEnabled=false",
            "-p:DebugSymbols=false",
            "-p:DebugType=None",
            "-p:AppxPackageDir=$packageRoot/",
            "--no-restore")

        $packages = @(Get-ChildItem -LiteralPath $packageRoot -Recurse -File -Filter "*.msix" |
            Where-Object { $_.FullName -notmatch "\\Dependencies\\" })
        if ($packages.Count -ne 1) {
            throw "Expected one application MSIX, but found $($packages.Count)."
        }

        $signTool = Get-ChildItem -LiteralPath (Join-Path $env:NUGET_PACKAGES "microsoft.windows.sdk.buildtools") `
            -Recurse -File -Filter "signtool.exe" |
            Where-Object { $_.FullName -match "\\x64\\signtool\.exe$" } |
            Sort-Object FullName -Descending |
            Select-Object -First 1
        if ($null -eq $signTool) {
            throw "signtool.exe was not found in the project-local NuGet cache."
        }

        $signedPackage = Join-Path $releaseRoot "FluenityHub-$Version-win-x64.msix"
        Copy-Item -LiteralPath $packages[0].FullName -Destination $signedPackage -Force
        if ($useCertificateStore) {
            & $signTool.FullName sign /fd SHA256 /s My /sha1 $expectedSignerThumbprint $signedPackage
        }
        else {
            $protectedPassword = Import-Clixml -LiteralPath $passwordPath
            $plainPassword = Get-PlainTextPassword $protectedPassword
            try { & $signTool.FullName sign /fd SHA256 /f $pfxPath /p $plainPassword $signedPackage }
            finally { $plainPassword = $null }
        }
        if ($LASTEXITCODE -ne 0) {
            throw "signtool failed with exit code $LASTEXITCODE."
        }

        $expectedCertificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($cerPath)
        try {
            $signature = Get-AuthenticodeSignature -LiteralPath $signedPackage
            if ($null -eq $signature.SignerCertificate -or
                $signature.SignerCertificate.Thumbprint -ne $expectedSignerThumbprint -or
                $expectedCertificate.Thumbprint -ne $expectedSignerThumbprint) {
                throw "The signed package certificate does not match the original 1.0.0 release certificate."
            }
        }
        finally {
            $expectedCertificate.Dispose()
        }

        Copy-Item -LiteralPath $cerPath -Destination (Join-Path $releaseRoot "FluenityHub-SelfSigned.cer") -Force
    }

    $hashLines = Get-ChildItem -LiteralPath $releaseRoot -File |
        Where-Object { $_.Name -ne "SHA256SUMS.txt" } |
        Sort-Object Name |
        ForEach-Object {
            $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            "$hash  $($_.Name)"
        }
    Set-Content -LiteralPath (Join-Path $releaseRoot "SHA256SUMS.txt") -Value $hashLines -Encoding utf8

    Write-Host "Release artifacts: $releaseRoot"
}
finally {
    Pop-Location
}
