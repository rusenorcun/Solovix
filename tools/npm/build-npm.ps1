<#
.SYNOPSIS
  Builds the npm package "solovix" (CLI, terminal UI and daemon) for a release.

.DESCRIPTION
  Takes solovix.exe and solovix-daemon.exe from the release's terminal zip and writes
  output\npm\solovix-<version>.tgz. Both exes are NativeAOT, so the package needs no .NET.
  Nothing is published; run `npm publish <tgz>` yourself (see docs\release.md).

.PARAMETER Version
  Release version without "v", e.g. 1.2.0.

.PARAMETER ZipPath
  Local solovix-terminal-win-x64.zip. Without it the zip of the GitHub release is downloaded.

.EXAMPLE
  .\tools\npm\build-npm.ps1 -Version 1.2.0 -ZipPath .\output\terminal\solovix-terminal-win-x64.zip
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [string] $ZipPath
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$out = Join-Path $root 'output\npm'
$stage = Join-Path $out 'package'
$work = Join-Path $out 'work'

Remove-Item $stage, $work -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force (Join-Path $stage 'dist'), $work | Out-Null

if (-not $ZipPath) {
    $ZipPath = Join-Path $work 'terminal.zip'
    $url = "https://github.com/rusenorcun/Solovix/releases/download/v$Version/solovix-terminal-win-x64.zip"
    Write-Host "Downloading $url ..."
    Invoke-WebRequest $url -OutFile $ZipPath -UseBasicParsing
}
Expand-Archive $ZipPath (Join-Path $work 'zip') -Force
foreach ($exe in 'solovix.exe', 'solovix-daemon.exe') {
    Copy-Item (Join-Path $work "zip\$exe") (Join-Path $stage "dist\$exe")
}
Copy-Item (Join-Path $PSScriptRoot 'README.md') $stage
Copy-Item (Join-Path $root 'LICENSE') $stage

# No "scripts": nothing runs at install time. npm links the exe itself as the `solovix` command.
$package = [ordered]@{
    name        = 'solovix'
    version     = $Version
    description = 'Local LLM router and VRAM coordinator for Windows: the solovix command, terminal UI and background service.'
    keywords    = @('llm', 'ollama', 'gateway', 'vram', 'gpu', 'cli', 'openai', 'windows')
    homepage    = 'https://github.com/rusenorcun/Solovix'
    bugs        = 'https://github.com/rusenorcun/Solovix/issues'
    repository  = [ordered]@{ type = 'git'; url = 'git+https://github.com/rusenorcun/Solovix.git' }
    license     = 'SEE LICENSE IN LICENSE'
    author      = 'rusenorcun'
    os          = @('win32')
    cpu         = @('x64')
    bin         = [ordered]@{ solovix = 'dist/solovix.exe' }
    files       = @('dist/', 'README.md', 'LICENSE')
}
$json = $package | ConvertTo-Json -Depth 5
[IO.File]::WriteAllText((Join-Path $stage 'package.json'), $json + "`n", (New-Object Text.UTF8Encoding $false))

Push-Location $out
try {
    npm pack $stage --pack-destination $out | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'npm pack failed.' }
}
finally { Pop-Location }

Remove-Item $work -Recurse -Force
Write-Host "Package: $(Join-Path $out "solovix-$Version.tgz")"
