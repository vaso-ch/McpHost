[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$')]
    [string]$PackageName = ('McpHost-win-x64-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')),
    [string]$RestoreSource
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$outputRoot = Join-Path $repo 'artifacts/unpackaged'
$package = [IO.Path]::GetFullPath((Join-Path $outputRoot $PackageName))
$archive = $package + '.zip'
$scratch = Join-Path $repo ".build/publish-work/$PackageName"
if (-not $package.StartsWith([IO.Path]::GetFullPath($outputRoot).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Publish target must stay under artifacts/unpackaged.' }
foreach ($path in @($package, $archive, $scratch)) { if (Test-Path -LiteralPath $path) { throw 'Output already exists. Choose a new PackageName; the script never deletes an existing release.' } }
if ((Get-Command dotnet -ErrorAction Stop).CommandType -ne 'Application') { throw 'The .NET SDK executable is required.' }
Push-Location $repo
try {
    $sdk = (& dotnet --version).Trim()
    if ($LASTEXITCODE -ne 0 -or $sdk -notmatch '^10\.0\.\d+$') { throw 'Install a stable .NET 10 SDK compatible with global.json.' }
    Write-Output "Publish: FDD win-x64; SDK $sdk; Release; unpackaged."
    & dotnet --info
    if ($LASTEXITCODE -ne 0) { Write-Warning 'dotnet --info could not enumerate all workload details; SDK version and shared runtimes are checked separately.' }
    & dotnet --list-runtimes
    if ($LASTEXITCODE -ne 0) { throw 'Runtime enumeration failed.' }
    New-Item -ItemType Directory -Path $package, $scratch -Force | Out-Null
    # Preserve the repository's pinned lock files; add RID targets only to scratch copies.
    $lockRoot = Join-Path $scratch 'locks'
    New-Item -ItemType Directory -Path $lockRoot -Force | Out-Null
    foreach ($name in @('McpHost.Contracts', 'McpHost.Core', 'McpHost', 'McpHost.Tray', 'McpHost.StdioShim', 'McpHost.Notify')) {
        Copy-Item -LiteralPath (Join-Path $repo "$name/packages.lock.json") -Destination (Join-Path $lockRoot "$name.packages.lock.json")
    }
    $publishProps = Join-Path $scratch 'publish.props'
    $escapedProps = [Security.SecurityElement]::Escape((Join-Path $repo 'Directory.Build.props'))
    $escapedLocks = [Security.SecurityElement]::Escape($lockRoot)
    ('<Project><Import Project="' + $escapedProps + '" /><PropertyGroup><NuGetLockFilePath>' + $escapedLocks + '/$(MSBuildProjectName).packages.lock.json</NuGetLockFilePath></PropertyGroup></Project>') |
        Set-Content -LiteralPath $publishProps -Encoding UTF8
    $projects = @(
        @{ Name = 'McpHost'; Tfm = 'net10.0'; Folder = 'host' },
        @{ Name = 'McpHost.Tray'; Tfm = 'net10.0-windows'; Folder = '' },
        @{ Name = 'McpHost.StdioShim'; Tfm = 'net10.0'; Folder = 'shim' },
        @{ Name = 'McpHost.Notify'; Tfm = 'net10.0'; Folder = 'shim' }
    )
    foreach ($project in $projects) {
        $destination = if ($project.Folder) { Join-Path $package $project.Folder } else { $package }
        $publishArgs = @('publish', "$($project.Name)/$($project.Name).csproj", '-c', 'Release', '-f', $project.Tfm,
            '-r', 'win-x64', '--self-contained', 'false', '--artifacts-path', $scratch, '-o', $destination,
            '-p:DebugType=None', '-p:DebugSymbols=false', '-p:NuGetAudit=false', "-p:DirectoryBuildPropsPath=$publishProps")
        if ($RestoreSource) { $publishArgs += @('--source', $RestoreSource) }
        & dotnet @publishArgs
        if ($LASTEXITCODE -ne 0) { throw "Publish failed for $($project.Name). No archive was produced." }
    }
    # Include only reviewed manuals. No recursive copy or fallback to internal documents.
    $public = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'package-docs.psd1')
    foreach ($relative in $public.Documents) {
        $source = Join-Path $repo $relative
        $destination = Join-Path $package $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        Copy-Item -LiteralPath $source -Destination $destination
    }
    New-Item -ItemType Directory -Path (Join-Path $package 'scripts') -Force | Out-Null
    foreach ($name in @('publish-unpackaged.ps1', 'test-unpackaged.ps1', 'package-docs.psd1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination (Join-Path $package 'scripts')
    }
    $entries = @(Get-ChildItem -LiteralPath $package -Recurse -File | Sort-Object FullName | ForEach-Object {
        [ordered]@{ path = $_.FullName.Substring($package.Length + 1).Replace('\','/'); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    })
    [ordered]@{ package = $PackageName; mode = 'FDD'; rid = 'win-x64'; sdk = $sdk; configuration = 'Release'; created_utc = [DateTime]::UtcNow.ToString('O'); files = $entries } |
        ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $package 'package-manifest.json') -Encoding UTF8
    & (Join-Path $PSScriptRoot 'test-unpackaged.ps1') -PackageDirectory $package
    Compress-Archive -Path (Join-Path $package '*') -DestinationPath $archive -CompressionLevel Optimal
    & (Join-Path $PSScriptRoot 'test-unpackaged.ps1') -PackageDirectory $package -ArchivePath $archive
    $digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    "$digest  $PackageName.zip" | Set-Content -LiteralPath ($archive + '.sha256') -Encoding ASCII
    Write-Output "Archive: $archive"
    Write-Output "SHA256: $digest"
} finally { Pop-Location }
