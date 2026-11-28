#!/usr/bin/env pwsh
<#
.SYNOPSIS
Builds PhotinoNETUtils and copies its DLL and npm tarball into the configured projects.

.DESCRIPTION
The targets come from a JSON config file, so this script contains no project paths or names.

Create build-and-copy.config.json (git-ignored) from build-and-copy.config.example.json:

    {
      "libsDirectory": "Libs",
      "userInterfaceDirectory": "UserInterface",
      "targets": [
        { "name": "MyApp", "path": "../MyApp/MyApp" }
      ]
    }

Each target gets:

    <target>/<libsDirectory>/PhotinoNETUtils.dll
    <target>/<libsDirectory>/PhotinoNETUtils.Generators.dll
    <target>/<libsDirectory>/photino-net-utils-bridge-<version>.tgz

The "@photino-net-utils/bridge" dependency in <target>/<userInterfaceDirectory>/package.json
is updated to point at that tarball, unless that file does not exist.

.PARAMETER Config
Config file. Defaults to build-and-copy.config.json next to this script.

.PARAMETER SkipNpm
Do not rebuild/pack the npm package; copy the existing tarball.

.PARAMETER SkipTargetInstall
Do not run npm install in the target projects.

.EXAMPLE
pwsh ./build-and-copy.ps1

.EXAMPLE
pwsh ./build-and-copy.ps1 -Config ./my-targets.json -SkipTargetInstall
#>
[CmdletBinding()]
param(
    [string]$Config = (Join-Path $PSScriptRoot 'build-and-copy.config.json'),
    [switch]$SkipNpm,
    [switch]$SkipTargetInstall
)

$ErrorActionPreference = 'Stop'

function Update-LockIntegrity([string]$LockPath, [string]$Package, [string]$Integrity) {
    if (-not (Test-Path $LockPath)) { return }

    $text = Get-Content $LockPath -Raw
    $pattern = '("node_modules/' + [regex]::Escape($Package) + '"\s*:\s*\{[^{}]*?"integrity"\s*:\s*")[^"]+(")'
    $updated = [regex]::Replace($text, $pattern, { param($match) $match.Groups[1].Value + $Integrity + $match.Groups[2].Value })

    if ($updated -ne $text) { Set-Content -Path $LockPath -Value $updated -NoNewline }
}

function Tarball-Integrity([string]$Path) {
    $hash = [Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes($Path))
    return 'sha512-' + [Convert]::ToBase64String($hash)
}

$root = $PSScriptRoot
$project = Join-Path $root 'PhotinoNETUtils\PhotinoNETUtils.csproj'
$ui = Join-Path $root 'UserInterface'
$npmManifest = Join-Path $ui 'package.json'
$readConfig = Join-Path $root 'scripts/read-config.mjs'
$setDependency = Join-Path $root 'scripts/set-bridge-dependency.mjs'

if (-not (Test-Path $project)) { throw "Project not found: $project" }
if (-not (Test-Path $npmManifest)) { throw "npm package not found: $ui" }
if (-not (Test-Path $Config)) {
    throw "Config not found: $Config. Copy build-and-copy.config.example.json to build-and-copy.config.json and edit it."
}

$resolvedConfig = (Resolve-Path $Config).Path
$rows = & node $readConfig $resolvedConfig
if ($LASTEXITCODE -ne 0) { throw "Could not read $resolvedConfig" }

$targets = foreach ($row in @($rows)) {
    $parts = $row -split "`t"
    [pscustomobject]@{
        Name = $parts[0]
        Path = $parts[1]
        Libs = $parts[2]
        Ui = $parts[3]
    }
}

if (-not $targets -or $targets.Count -eq 0) { throw 'The config has no targets.' }

$libraryVersion = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
$npmVersion = (Get-Content $npmManifest -Raw | ConvertFrom-Json).version

if ($libraryVersion -ne $npmVersion) {
    Write-Warning "Version mismatch: library $libraryVersion, npm package $npmVersion"
}

Write-Host "Building PhotinoNETUtils $libraryVersion (Release)..." -ForegroundColor Cyan
dotnet build $project -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed' }

$dll = Join-Path $root 'PhotinoNETUtils\bin\Release\net11.0\PhotinoNETUtils.dll'
if (-not (Test-Path $dll)) { throw "DLL not found: $dll" }
$dllHash = (Get-FileHash $dll -Algorithm SHA256).Hash

$generator = Join-Path $root 'PhotinoNETUtils.Generators\bin\Release\netstandard2.0\PhotinoNETUtils.Generators.dll'
if (-not (Test-Path $generator)) { throw "Generator not found: $generator" }
$generatorHash = (Get-FileHash $generator -Algorithm SHA256).Hash

$codeGenProject = Join-Path $root 'PhotinoNETUtils.CodeGen\PhotinoNETUtils.CodeGen.csproj'
$codeGenRids = @('win-x64', 'linux-x64')
Write-Host 'Building the TypeScript settings generator (win-x64, linux-x64)...' -ForegroundColor Cyan
$codeGenBinaries = @{}

foreach ($rid in $codeGenRids) {
    $output = Join-Path $root "PhotinoNETUtils.CodeGen\bin\Release\$rid\publish"
    dotnet publish $codeGenProject -c Release -r $rid -o $output --nologo
    if ($LASTEXITCODE -ne 0) { throw "code generator publish failed ($rid)" }

    $binary = Join-Path $output $(if ($rid -like 'win-*') { 'PhotinoNETUtils.CodeGen.exe' } else { 'PhotinoNETUtils.CodeGen' })
    if (-not (Test-Path $binary)) { throw "Code generator not found: $binary" }
    $codeGenBinaries[$rid] = $binary
}

$tgzName = "photino-net-utils-bridge-$npmVersion.tgz"
$tgz = Join-Path $ui $tgzName

$site = Join-Path $root 'Site'
$siteVersion = (Get-Content (Join-Path $site 'package.json') -Raw | ConvertFrom-Json).version
$siteTgzName = "photino-net-utils-site-$siteVersion.tgz"
$siteTgz = Join-Path $site $siteTgzName

if (-not $SkipNpm) {
    if (-not (Test-Path (Join-Path $ui 'node_modules'))) {
        Write-Host 'Installing the npm package dependencies...' -ForegroundColor Cyan
        Push-Location $ui
        try { npm install --no-audit --no-fund } finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) { throw 'npm install failed' }
    }

    Write-Host "Packing $tgzName..." -ForegroundColor Cyan
    Push-Location $ui
    try { npm run pack } finally { Pop-Location }
    if ($LASTEXITCODE -ne 0) { throw 'npm run pack failed' }

    Write-Host "Packing $siteTgzName..." -ForegroundColor Cyan
    Push-Location $site
    try { npm run pack } finally { Pop-Location }
    if ($LASTEXITCODE -ne 0) { throw 'npm run pack failed for the site package' }
}

if (-not (Test-Path $tgz)) { throw "npm tarball not found: $tgz" }
if (-not (Test-Path $siteTgz)) { throw "npm tarball not found: $siteTgz" }

$tgzIntegrity = Tarball-Integrity $tgz
$siteTgzIntegrity = Tarball-Integrity $siteTgz

foreach ($target in $targets) {
    # A target path in the config is relative to this repository, not to wherever the script was
    # started from.
    $targetRoot = [IO.Path]::GetFullPath($target.Path, $root)

    if (-not (Test-Path $targetRoot)) {
        Write-Warning "Skipping $($target.Name): $targetRoot does not exist"
        continue
    }

    $libDirectory = Join-Path $targetRoot $target.Libs
    New-Item -ItemType Directory -Force -Path $libDirectory | Out-Null

    $targetDll = Join-Path $libDirectory 'PhotinoNETUtils.dll'
    $targetHash = if (Test-Path $targetDll) { (Get-FileHash $targetDll -Algorithm SHA256).Hash } else { '' }
    if ($targetHash -ne $dllHash) { Copy-Item $dll $targetDll -Force }

    $targetGenerator = Join-Path $libDirectory 'PhotinoNETUtils.Generators.dll'
    $targetGeneratorHash =
        if (Test-Path $targetGenerator) { (Get-FileHash $targetGenerator -Algorithm SHA256).Hash } else { '' }
    if ($targetGeneratorHash -ne $generatorHash) { Copy-Item $generator $targetGenerator -Force }

    $targetCodeGen = Join-Path $libDirectory 'CodeGen'
    if (Test-Path $targetCodeGen) { Remove-Item -Recurse -Force $targetCodeGen }
    foreach ($rid in $codeGenRids) {
        $ridDirectory = Join-Path $targetCodeGen $rid
        New-Item -ItemType Directory -Path $ridDirectory -Force | Out-Null
        Copy-Item $codeGenBinaries[$rid] $ridDirectory -Force
    }

    # Windows has no executable bit, so a Linux checkout of the copied Linux binary would be a plain
    # file and the build would fail with "Permission denied". Record the bit in the target's index.
    git -C $targetRoot update-index --add --chmod=+x "$($target.Libs)/CodeGen/linux-x64/PhotinoNETUtils.CodeGen" 2>$null

    Get-ChildItem $libDirectory -Filter 'photino-net-utils-bridge-*.tgz' -File |
        Where-Object Name -ne $tgzName |
        Remove-Item -Force
    Copy-Item $tgz (Join-Path $libDirectory $tgzName) -Force

    Get-ChildItem $libDirectory -Filter 'photino-net-utils-site-*.tgz' -File |
        Where-Object Name -ne $siteTgzName |
        Remove-Item -Force
    Copy-Item $siteTgz (Join-Path $libDirectory $siteTgzName) -Force

    $appUi = Join-Path $targetRoot $target.Ui
    $appManifest = Join-Path $appUi 'package.json'

    if (Test-Path $appManifest) {
        & node $setDependency $appManifest $libDirectory $tgzName
        if ($LASTEXITCODE -ne 0) { throw "Could not update $appManifest" }

        Update-LockIntegrity (Join-Path $appUi 'package-lock.json') '@photino-net-utils/bridge' $tgzIntegrity

        if (-not $SkipTargetInstall) {
            $installed = Join-Path $appUi 'node_modules\@photino-net-utils\bridge'
            if (Test-Path $installed) { Remove-Item -Recurse -Force $installed }

            Write-Host "Installing the shared bridge in $appUi..." -ForegroundColor Cyan
            Push-Location $appUi
            try { npm install --force --no-audit --no-fund } finally { Pop-Location }
            if ($LASTEXITCODE -ne 0) { throw "npm install failed in $appUi" }
        }
    }

    # A project that has a site takes its pages from the shared package, so only its own data travels
    # with it. The site sits next to the project folder, not inside it.
    $appSite = Join-Path $targetRoot 'Site'
    if (-not (Test-Path (Join-Path $appSite 'package.json'))) {
        $appSite = Join-Path (Split-Path $targetRoot -Parent) 'Site'
    }

    $appSiteManifest = Join-Path $appSite 'package.json'

    if (Test-Path $appSiteManifest) {
        & node $setDependency $appSiteManifest $libDirectory $siteTgzName '@photino-net-utils/site'
        if ($LASTEXITCODE -ne 0) { throw "Could not update $appSiteManifest" }

        Update-LockIntegrity (Join-Path $appSite 'package-lock.json') '@photino-net-utils/site' $siteTgzIntegrity

        if (-not $SkipTargetInstall) {
            $installedSite = Join-Path $appSite 'node_modules\@photino-net-utils\site'
            if (Test-Path $installedSite) { Remove-Item -Recurse -Force $installedSite }

            Write-Host "Installing the shared site in $appSite..." -ForegroundColor Cyan
            Push-Location $appSite
            try { npm install --force --no-audit --no-fund } finally { Pop-Location }
            if ($LASTEXITCODE -ne 0) { throw "npm install failed in $appSite" }
        }
    }

    Write-Host "Copied to $libDirectory" -ForegroundColor Green
}

Write-Host 'Done.' -ForegroundColor Green
