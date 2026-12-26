[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$PackageDirectory, [string]$ArchivePath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$packageRoot = [IO.Path]::GetFullPath($PackageDirectory).TrimEnd([IO.Path]::DirectorySeparatorChar)
if (-not (Test-Path -LiteralPath $packageRoot -PathType Container)) { throw 'Package directory is missing.' }
$public = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'package-docs.psd1')
$required = @(
    'McpHost.Tray.exe', 'McpHost.Tray.dll', 'McpHost.Tray.deps.json', 'McpHost.Tray.runtimeconfig.json',
    'host/McpHost.exe', 'host/McpHost.dll', 'host/McpHost.deps.json', 'host/McpHost.runtimeconfig.json',
    'shim/McpHost.StdioShim.exe', 'shim/McpHost.StdioShim.dll', 'shim/McpHost.StdioShim.deps.json', 'shim/McpHost.StdioShim.runtimeconfig.json',
    'shim/McpHost.Notify.exe', 'shim/McpHost.Notify.dll', 'shim/McpHost.Notify.deps.json', 'shim/McpHost.Notify.runtimeconfig.json',
    'Assets/settings.template.json', 'package-manifest.json',
    'scripts/publish-unpackaged.ps1', 'scripts/test-unpackaged.ps1', 'scripts/package-docs.psd1'
) + $public.Documents
foreach ($relative in $required) { if (-not (Test-Path -LiteralPath (Join-Path $packageRoot $relative) -PathType Leaf)) { throw "Required package file missing: $relative" } }
$files = @(Get-ChildItem -LiteralPath $packageRoot -Recurse -File)
foreach ($item in Get-ChildItem -LiteralPath $packageRoot -Recurse) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Links are not permitted in packages.' }
}
foreach ($file in $files) {
    $relative = $file.FullName.Substring($packageRoot.Length + 1).Replace('\', '/')
    if ($relative -match '^(docs|scripts)/' -or $file.Extension -eq '.md') {
        if ($relative -notin $required) { throw "Unapproved document or script: $relative" }
        if ($file.Extension -eq '.md' -and (Select-String -LiteralPath $file.FullName -Quiet -Pattern '<!--\s*(task-editor|document-meta|task-meta|task:|requirement:|section:)|[a-z]:[\\/]Users[\\/]')) {
            throw "Internal metadata or local user path in $relative"
        }
    }
    if ($relative -match '(?i)(^|/)(LocalAppData|audit|diagnostics|sessions|\.git|\.codex|\.grokbot)(/|$)' -or
        $file.Name -match '(?i)^(settings\.json|settings\.lock|secrets\.json|local\.settings\.json|\.env.*)$' -or
        $file.Extension -match '(?i)^\.(msix|msixbundle|appx|appxbundle|pfx|key|pem|jsonl|log)$') { throw "Forbidden state/package file: $relative" }
    if ($relative -notmatch '^(docs|scripts)/' -and $file.Name -ne 'package-manifest.json' -and
        $relative -notin @('README.md','Assets/McpHost.ico','Assets/settings.template.json') -and
        $file.Name -notmatch '(?i)\.(dll|exe|deps\.json|runtimeconfig\.json)$') { throw "Unexpected runtime output: $relative" }
}
foreach ($relative in @('McpHost.Tray', 'host/McpHost', 'shim/McpHost.StdioShim', 'shim/McpHost.Notify')) {
    $config = Get-Content -LiteralPath (Join-Path $packageRoot "$relative.runtimeconfig.json") -Raw | ConvertFrom-Json
    if ($config.runtimeOptions.tfm -ne 'net10.0') { throw 'Only .NET 10 is accepted.' }
    if ($config.runtimeOptions.PSObject.Properties.Name -contains 'includedFrameworks') { throw 'Expected framework-dependent output.' }
    $frameworks = @()
    if ($config.runtimeOptions.PSObject.Properties.Name -contains 'frameworks') { $frameworks += $config.runtimeOptions.frameworks }
    if ($config.runtimeOptions.PSObject.Properties.Name -contains 'framework') { $frameworks += $config.runtimeOptions.framework }
    if ($frameworks.Count -eq 0 -or @($frameworks | Where-Object { $_.version -notmatch '^10\.' }).Count -gt 0) { throw 'Missing or non-.NET 10 shared framework.' }
    $names = @($frameworks | ForEach-Object { $_.name })
    if ($names -notcontains 'Microsoft.NETCore.App') { throw 'Missing Microsoft.NETCore.App reference.' }
    if ($relative -eq 'host/McpHost' -and $names -notcontains 'Microsoft.AspNetCore.App') { throw 'Missing ASP.NET Core shared framework.' }
    if ($relative -eq 'McpHost.Tray' -and $names -notcontains 'Microsoft.WindowsDesktop.App') { throw 'Missing Windows Desktop shared framework.' }
    $deps = Get-Content -LiteralPath (Join-Path $packageRoot "$relative.deps.json") -Raw | ConvertFrom-Json
    if ($deps.runtimeTarget.name -notmatch '/win-x64$') { throw 'Expected win-x64 dependency target.' }
    if (@($deps.libraries.PSObject.Properties.Name | Where-Object { $_ -match '(?i)(Playwright|OfficeBridge)' }).Count -ne 0) { throw 'Future integration dependency found.' }
    if ($relative -ne 'shim/McpHost.StdioShim' -and
        @($deps.libraries.PSObject.Properties.Name | Where-Object { $_ -match '^Telegram\.Bot/' }).Count -ne 1) { throw 'Telegram.Bot dependency missing.' }
    $bytes = [IO.File]::ReadAllBytes((Join-Path $packageRoot "$relative.exe"))
    $offset = [BitConverter]::ToInt32($bytes, 0x3c)
    if ([BitConverter]::ToUInt16($bytes, $offset + 4) -ne 0x8664) { throw 'Expected an x64 apphost.' }
}
# A local copy with real recipients, project paths or secrets must never reach the ZIP.
foreach ($relative in @('docs/settings.template.json', 'Assets/settings.template.json')) {
    $content = [IO.File]::ReadAllText((Join-Path $packageRoot $relative)).ReplaceLineEndings([string][char]10).TrimEnd()
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($content)))
    if ($hash -ne $public.TemplateHash) { throw "Unreviewed settings template: $relative" }
}
$template = Get-Content -LiteralPath (Join-Path $packageRoot 'docs/settings.template.json') -Raw | ConvertFrom-Json
if (@($template.keys).Count -ne 0) { throw 'The template must contain no keys.' }
foreach ($flag in @('demo','telegramUser','telegramBot','elementUser','excel','word','office','playwright','writeEnabled')) {
    if ($template.configuration.modules.$flag -ne $false) { throw 'Template module flags must default off.' }
}
$manifest = Get-Content -LiteralPath (Join-Path $packageRoot 'package-manifest.json') -Raw | ConvertFrom-Json
if ($manifest.mode -ne 'FDD' -or $manifest.rid -ne 'win-x64') { throw 'Unexpected manifest publish mode.' }
if (@($manifest.files).Count -ne $files.Count - 1) { throw 'Manifest file count mismatch.' }
foreach ($entry in $manifest.files) {
    $path = [IO.Path]::GetFullPath((Join-Path $packageRoot $entry.path))
    if (-not $path.StartsWith($packageRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Manifest path escapes package.' }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.sha256) { throw "Manifest hash mismatch: $($entry.path)" }
}
if ($ArchivePath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead([IO.Path]::GetFullPath($ArchivePath))
    try {
        $entries = @($archive.Entries | Where-Object { $_.Name -ne '' })
        if ($entries.Count -ne $files.Count) { throw 'Archive file count mismatch.' }
        foreach ($entry in $entries) {
            $name = $entry.FullName.Replace('\','/')
            if ($name.StartsWith('/') -or $name.Split('/') -contains '..') { throw 'Unsafe archive path.' }
            $local = Join-Path $packageRoot $name
            if (-not (Test-Path -LiteralPath $local -PathType Leaf)) { throw 'Unexpected archive file.' }
            $stream = $entry.Open(); $hash = [Security.Cryptography.SHA256]::Create()
            try { $digest = [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','') }
            finally { $stream.Dispose(); $hash.Dispose() }
            if ($digest -ne (Get-FileHash -LiteralPath $local -Algorithm SHA256).Hash) { throw 'Archive content hash mismatch.' }
        }
    } finally { $archive.Dispose() }
}
$notify = Join-Path $packageRoot 'shim/McpHost.Notify.exe'
$usage = & $notify --help
if ($LASTEXITCODE -ne 0 -or ($usage -join ' ') -notmatch 'decision-get') { throw 'Notify help failed.' }
foreach ($flag in @('--key','--token','--secret')) {
    $result = & $notify --help $flag 2>&1
    if ($LASTEXITCODE -ne 2 -or $result) { throw 'Secret argument was not rejected silently.' }
}
Write-Output "PASS: FDD win-x64 layout; $($files.Count) files; .NET 10 framework references; x64 apphosts; matching manifest/archive hashes; no user state or MSIX."
