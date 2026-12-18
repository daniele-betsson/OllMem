<#
.SYNOPSIS
  OllMem installer for Windows (on macOS and Linux use install.sh).

.DESCRIPTION
  Installs OllMem from this checkout as .NET tools, then hands over to
  `ollmem-mcp setup`, which asks how you want to use OllMem (MCP server, HTTP
  API or both), how memories are understood (Ollama, in-process models, or
  simple keyword matching) and where they live (SQLite, a git-synced repo,
  Google Cloud Firestore or in-memory), writes the configuration with a fresh
  master encryption key, registers the MCP server with your AI tools, installs
  the agent hooks and can start the HTTP API at logon.

  Every option is `ollmem-mcp setup`'s (pass --help to list them):

    .\install.ps1
    .\install.ps1 --yes --mode both --matching simple --persistence sqlite
    .\install.ps1 --uninstall

  Re-running is safe: it updates the tools to this checkout, keeps the master
  key, and backs up every file it changes.
#>
$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
if (-not (Test-Path (Join-Path $repo 'OllMem.slnx'))) {
    throw 'install.ps1 must live in the OllMem repository root (OllMem.slnx not found)'
}
$toolsDir = Join-Path $HOME '.dotnet\tools'
$mcp = Join-Path $toolsDir 'ollmem-mcp.exe'

function Write-Info($text) { Write-Host '==> ' -ForegroundColor Green -NoNewline; Write-Host $text }
function Write-Note($text) { Write-Host "    $text" -ForegroundColor DarkGray }

# Uninstall: setup removes the installation, then the tools go.
if ($args -contains '--uninstall') {
    if (-not (Test-Path $mcp)) { throw 'ollmem-mcp is not installed - nothing to uninstall' }
    & $mcp setup @args
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    foreach ($tool in 'OllMem.Api', 'OllMem.Mcp') {
        dotnet tool uninstall -g $tool *> $null
        if ($LASTEXITCODE -eq 0) { Write-Note "removed the $tool tool" }
    }
    exit 0
}

Write-Host ''
Write-Host 'OllMem installer' -ForegroundColor White
Write-Info 'Checking dependencies'
$sdk = (Get-Command dotnet -ErrorAction SilentlyContinue) -and ((dotnet --list-sdks) -match '^10\.')
if (-not $sdk) {
    throw 'OllMem needs the .NET 10 SDK: winget install Microsoft.DotNet.SDK.10 (or https://dotnet.microsoft.com/download)'
}
Write-Note '.NET 10 SDK found'

# The tools, built from this checkout, with a version of their own each time so a
# re-run always updates them.
$feed = Join-Path ([IO.Path]::GetTempPath()) ("ollmem-" + [Guid]::NewGuid().ToString('N'))
$version = '0.0.0-local.' + [DateTime]::UtcNow.ToString('yyyyMMddHHmmss')
try {
    Write-Info 'Building OllMem (dotnet pack, first run downloads packages)'
    foreach ($project in 'OllMem.Mcp', 'OllMem.Api') {
        dotnet pack (Join-Path $repo "src\$project") -c Release -o $feed -p:Version=$version --nologo -v quiet | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "building $project failed" }
    }

    $installed = dotnet tool list -g
    foreach ($tool in 'OllMem.Mcp', 'OllMem.Api') {
        $present = $installed -match "^$([regex]::Escape($tool.ToLowerInvariant())) "
        # The API tool only when it is there already; setup installs it when you choose the API.
        if ($tool -eq 'OllMem.Api' -and -not $present) { continue }
        $action = if ($present) { 'update' } else { 'install' }
        dotnet tool $action -g $tool --add-source $feed --version $version | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "could not $action the $tool tool (is it running? close the apps that use OllMem and stop the API first)" }
    }
    Write-Note "ollmem-mcp $version installed in $toolsDir"
    if (-not (($env:PATH -split ';') -contains $toolsDir)) {
        Write-Note "$toolsDir is not on your PATH yet - open a new terminal to use ollmem-mcp"
    }

    # Everything else is `ollmem-mcp setup`.
    & $mcp setup --add-source $feed @args
    exit $LASTEXITCODE
}
finally {
    Remove-Item -Recurse -Force $feed -ErrorAction SilentlyContinue
}
