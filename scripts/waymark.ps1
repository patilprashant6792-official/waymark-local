<#
.SYNOPSIS
    Installs, updates, starts, stops and removes Waymark for the current Windows user.

.DESCRIPTION
    install    builds Waymark from this repository into %LOCALAPPDATA%\Waymark\app, starts it when you sign in, and opens it.
    update     pulls the latest version of the repository and installs it. Your data is not touched.
    uninstall  stops and removes Waymark. Your data stays unless -RemoveData is given.
    start, stop, open, status   do what they say.
    run        is what the sign-in task calls: it starts the program and keeps a short last-run log.

    Your data (database, keys, secrets) lives in %LOCALAPPDATA%\Waymark and is never part of the app folder.
    Waymark runs as you, not as a Windows service: its keys, folders and git credentials belong to your account.

    The waymark command of the NuGet package Waymark.Local calls this script too, with -Package: install then copies the built program out of
    the package (-From FOLDER -PackageVersion VERSION) instead of building a clone, and update gets the newest package. The rest is the same.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('install', 'update', 'uninstall', 'start', 'stop', 'open', 'status', 'run')]
    [string] $Command = 'status',

    [switch] $RemoveData,

    [switch] $Package,
    [string] $From,
    [string] $PackageVersion,

    # The waymark command that started an update: Windows cannot replace a program that still runs, so the script waits for its end.
    [int] $WaitFor
)

$ErrorActionPreference = 'Stop'

$AdminPort = if ($env:Waymark__AdminPort) { [int] $env:Waymark__AdminPort } else { 47100 }
$McpPort = if ($env:Waymark__McpPort) { [int] $env:Waymark__McpPort } else { 47101 }
$AdminUrl = 'http://localhost:' + $AdminPort

$TaskName = 'Waymark'
$DataDir = Join-Path $env:LOCALAPPDATA 'Waymark'
$AppDir = Join-Path $DataDir 'app'
$LogDir = Join-Path $DataDir 'logs'
$Exe = Join-Path $AppDir 'Waymark.Host.exe'
$InstalledScript = Join-Path $DataDir 'waymark.ps1'
$RepoFile = Join-Path $DataDir 'repo.path'
$VersionFile = Join-Path $DataDir 'version.txt'
$Programs = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$MenuShortcut = Join-Path $Programs 'Waymark.lnk'
$StartupShortcut = Join-Path $Programs 'Startup\Waymark.lnk'
$HiddenArguments = '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File'
$NuGetOrg = 'https://api.nuget.org/v3/index.json'

# Extra arguments for the build, set by the NuGet check when the clone cannot see nuget.org through its NuGet.Config files.
$script:BuildSources = @()

$PackageId = 'Waymark.Local'
# The version of the package the app came from. It is inside the app folder, so it always goes with the app it describes; a build of a clone has none.
$PackageFile = Join-Path $AppDir 'waymark.package'
$ToolsDir = Join-Path $(if ($env:DOTNET_CLI_HOME) { $env:DOTNET_CLI_HOME } else { $env:USERPROFILE }) '.dotnet\tools'
# A clone's own script always works on that clone, also when the installed copy came from a package.
$InClone = $PSScriptRoot -and (Test-Path (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Waymark.Host\Waymark.Host.csproj'))
$FromPackage = $Package.IsPresent -or ((Test-Path $PackageFile) -and -not $InClone)
$InstallHint = if ($FromPackage) { 'Run: waymark install' } else { 'Run install.cmd from the repository.' }

function Write-Step([string] $Text) { Write-Host ('==> ' + $Text) -ForegroundColor Cyan }
function Write-Good([string] $Text) { Write-Host ('    ' + $Text) -ForegroundColor Green }
function Write-Note([string] $Text) { Write-Host ('    ' + $Text) -ForegroundColor Yellow }

function Assert-Windows {
    if ([Environment]::OSVersion.Platform -ne 'Win32NT') {
        throw 'Waymark runs on Windows only.'
    }
}

# Any answer from the admin address, even an error page, means the program is up.
function Test-Up {
    try {
        $null = Invoke-WebRequest -Uri $AdminUrl -UseBasicParsing -TimeoutSec 2
        return $true
    }
    catch [System.Net.WebException] {
        return ($null -ne $_.Exception.Response)
    }
    catch {
        return $false
    }
}

function Wait-Up([int] $Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-Up) { return $true }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

function Get-RunningInstall {
    return @(Get-Process -Name 'Waymark.Host' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $Exe })
}

function Assert-PortsFree {
    foreach ($port in @($AdminPort, $McpPort)) {
        $connection = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -eq $connection) { continue }
        $owner = Get-Process -Id $connection.OwningProcess -ErrorAction SilentlyContinue
        if ($null -ne $owner -and $owner.Path -eq $Exe) { continue }
        $name = if ($null -ne $owner) { $owner.ProcessName } else { 'another program' }
        throw ('Port ' + $port + ' is already used by ' + $name + '. Close it, or give Waymark other ports with the user environment variables Waymark__AdminPort and Waymark__McpPort, and run this again.')
    }
}

function Test-Sdk {
    if ($null -eq (Get-Command dotnet -ErrorAction SilentlyContinue)) { return $false }
    $sdks = & dotnet --list-sdks 2>$null
    return [bool] ($sdks | Where-Object { $_ -match '^10\.' })
}

function Install-Sdk {
    if (Test-Sdk) {
        Write-Good '.NET 10 SDK found.'
        return
    }

    if ($null -eq (Get-Command winget -ErrorAction SilentlyContinue)) {
        throw 'The .NET 10 SDK is missing and winget is not available. Install the SDK from https://dotnet.microsoft.com/download/dotnet/10.0 and run this again.'
    }

    Write-Note 'The .NET 10 SDK is missing. Installing it with winget (this can take a few minutes)...'
    & winget install --id Microsoft.DotNet.SDK.10 --exact --silent --accept-package-agreements --accept-source-agreements
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
    if (-not (Test-Sdk)) {
        throw 'The .NET 10 SDK was installed but is not visible yet. Close this window, open a new one and run this again.'
    }

    Write-Good '.NET 10 SDK installed.'
}

function Find-Repo {
    $candidates = @()
    if ($PSScriptRoot) { $candidates += (Split-Path -Parent $PSScriptRoot) }
    if (Test-Path $RepoFile) { $candidates += (Get-Content $RepoFile -Raw).Trim() }
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path (Join-Path $candidate 'src\Waymark.Host\Waymark.Host.csproj'))) { return $candidate }
    }

    throw 'The Waymark repository was not found. Run install.cmd from the cloned repository.'
}

# Waymark starts ngrok as a child program. Ending only Waymark.Host.exe leaves that ngrok running on its own, and it keeps the app folder in use, so the folder cannot be replaced.
# These are the ngrok programs Waymark itself started (their command line is "http <MCP port> ... --log=stdout"); an ngrok you started by hand does not match and is left alone.
function Get-WaymarkTunnelProcesses {
    $pattern = '\bhttp\s+' + $McpPort + '\s.*--log=stdout'
    return @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'ngrok.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -match $pattern })
}

function Stop-WaymarkTunnel {
    foreach ($tunnel in Get-WaymarkTunnelProcesses) {
        Stop-Process -Id $tunnel.ProcessId -Force -ErrorAction SilentlyContinue
        $ended = Get-Process -Id $tunnel.ProcessId -ErrorAction SilentlyContinue
        if ($null -ne $ended) { $null = $ended.WaitForExit(10000) }
    }
}

function Stop-Waymark {
    if ($null -ne (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue)) {
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    }

    foreach ($process in Get-RunningInstall) {
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        $null = $process.WaitForExit(15000)
    }

    Stop-WaymarkTunnel
}

# Windows can keep a folder in use for a moment after its programs end (a closing handle, a virus scanner), so a few tries are made before giving up.
function Remove-AppDir {
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        if (-not (Test-Path $AppDir)) { return }
        try {
            Remove-Item $AppDir -Recurse -Force
            return
        }
        catch {
            if ($attempt -eq 5) {
                throw ('The old version in ' + $AppDir + ' could not be removed: ' + $_.Exception.Message + ' Something is still using that folder (a terminal opened inside it, or a program started from it). Close it and run this again. The old version was not changed except for being stopped.')
            }
            Start-Sleep -Seconds 1
        }
    }
}

# ---- NuGet source and ngrok ------------------------------------------------------------------------------------------

# Windows PowerShell turns a program's error output into a terminating error under $ErrorActionPreference = 'Stop'.
# This runs a program with that relaxed, for this call only, and returns its output lines; $LASTEXITCODE is the program's.
function Invoke-Quiet([string] $Program, [string[]] $Arguments) {
    $ErrorActionPreference = 'Continue'
    $output = & $Program @Arguments 2>$null
    return @($output | Where-Object { $null -ne $_ } | ForEach-Object { [string] $_ })
}

# What a build in the clone sees for nuget.org: 'enabled', 'disabled' or 'missing'. dotnet reads every NuGet.Config from the
# clone up, then the user's. The short list ('E <address>' or 'D <address>') is not translated, so it is the one parsed.
function Get-NuGetOrgState([string] $Repo) {
    Push-Location $Repo
    try { $lines = @(Invoke-Quiet 'dotnet' @('nuget', 'list', 'source', '--format', 'Short')) }
    finally { Pop-Location }
    $state = 'missing'
    foreach ($line in $lines) {
        $parts = @($line.Trim() -split '\s+')
        if ($parts.Count -lt 2 -or $parts[1].TrimEnd('/') -ine $NuGetOrg) { continue }
        if ($parts[0].StartsWith('E')) { return 'enabled' }
        $state = 'disabled'
    }
    return $state
}

# The name a source is registered under, from the detailed list ('  1.  nuget.org [Disabled]' and its address below); enabling needs it.
function Get-NuGetSourceName([string] $Repo, [string] $Url) {
    Push-Location $Repo
    try { $lines = @(Invoke-Quiet 'dotnet' @('nuget', 'list', 'source', '--format', 'Detailed')) }
    finally { Pop-Location }
    $name = $null
    foreach ($line in $lines) {
        if ($line -match '^\s*\d+\.\s+(.+?)\s+\[[^\]]+\]\s*$') { $name = $Matches[1]; continue }
        if ($name -and $line.Trim().TrimEnd('/') -ieq $Url) { return $name }
    }
    return $null
}

# Adds nuget.org to the user's own NuGet.Config, creating the file on a computer that never had one.
function Add-NuGetOrgSource {
    $config = Join-Path $env:APPDATA 'NuGet\NuGet.Config'
    if (-not (Test-Path $config)) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $config) -Force | Out-Null
        Set-Content -Path $config -Encoding UTF8 -Value @('<?xml version="1.0" encoding="utf-8"?>', '<configuration>', '  <packageSources>', '  </packageSources>', '</configuration>')
    }
    # The name nuget.org may already be taken by another address in that file.
    foreach ($name in @('nuget.org', 'nuget.org-v3')) {
        $null = Invoke-Quiet 'dotnet' @('nuget', 'add', 'source', $NuGetOrg, '--name', $name, '--configfile', $config)
        if ($LASTEXITCODE -eq 0) { return }
    }
}

# Null when nuget.org answers, otherwise why it did not.
function Test-NuGetOrg {
    $ProgressPreference = 'SilentlyContinue'
    try {
        # Windows PowerShell 5.1 may not offer TLS 1.2 by default, and nuget.org accepts nothing older.
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $null = Invoke-WebRequest -Uri $NuGetOrg -UseBasicParsing -TimeoutSec 15
        return $null
    }
    catch {
        return $_.Exception.Message
    }
}

# Every package Waymark uses comes from nuget.org. A fresh computer, or a NuGet.Config that lists other sources only,
# makes every package fail to restore (NU1100). nuget.org is only added or enabled when it answers: on a network that blocks it
# a company mirror usually serves the packages, and a source that cannot be reached would make the build fail (NU1301).
function Repair-NuGetSource([string] $Repo) {
    $state = Get-NuGetOrgState $Repo
    $problem = Test-NuGetOrg
    if ($state -eq 'enabled') {
        if ($problem) { Write-Note ('NuGet: nuget.org is set up but did not answer (' + $problem + '). The build downloads its packages from there: check the internet connection, VPN, proxy or firewall if it fails.') }
        else { Write-Good 'NuGet: nuget.org is set up.' }
        return
    }
    if ($problem) {
        Write-Note ('NuGet: nuget.org is ' + $state + ' and did not answer (' + $problem + '), so the package sources were left as they are. With a company package mirror that is fine; otherwise check the internet connection, VPN, proxy or firewall.')
        return
    }

    if ($state -eq 'disabled') {
        $name = Get-NuGetSourceName $Repo $NuGetOrg
        if ($name) {
            Push-Location $Repo
            try { $null = Invoke-Quiet 'dotnet' @('nuget', 'enable', 'source', $name) }
            finally { Pop-Location }
        }
    }
    else {
        Add-NuGetOrgSource
    }

    if ((Get-NuGetOrgState $Repo) -eq 'enabled') {
        if ($state -eq 'disabled') { Write-Good 'NuGet: nuget.org was disabled; it is enabled now.' }
        else { Write-Good ('NuGet: nuget.org was missing; it was added to ' + (Join-Path $env:APPDATA 'NuGet\NuGet.Config') + '.') }
        return
    }

    # A NuGet.Config in the clone or a folder above it (one with <clear />, say) hides the user's. This install uses nuget.org directly.
    $script:BuildSources = @('--source', $NuGetOrg)
    Push-Location $Repo
    try { $paths = @(Invoke-Quiet 'dotnet' @('nuget', 'config', 'paths')) }
    finally { Pop-Location }
    Write-Note ('NuGet: nuget.org stays hidden for builds in this folder; one of these files overrides it: ' + ($paths -join ', ') + '. This install uses nuget.org directly; other builds of the clone need nuget.org added to that file.')
}

# claude.ai reaches Waymark through ngrok; Claude Code does not need it. It is installed the way the Setup page installs it
# (winget, Microsoft Store source), and a failure only warns.
function Find-Ngrok {
    $command = Get-Command 'ngrok' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $command) { return $command.Source }
    foreach ($folder in @((Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps'), (Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Links'))) {
        $candidate = Join-Path $folder 'ngrok.exe'
        if (Test-Path $candidate) { return $candidate }
    }
    return $null
}

function Install-Ngrok {
    $found = Find-Ngrok
    if ($found) {
        Write-Good ('ngrok: found (' + $found + ').')
        return
    }
    if ($null -eq (Get-Command winget -ErrorAction SilentlyContinue)) {
        Write-Note 'ngrok: not installed, and winget is not available to install it. Only claude.ai needs it: install it from https://ngrok.com/downloads/windows before you set up the tunnel.'
        return
    }

    Write-Note 'ngrok: not installed. Installing it with winget (only claude.ai needs it)...'
    $ErrorActionPreference = 'Continue'
    & winget install ngrok --source msstore --silent --accept-package-agreements --accept-source-agreements | Out-Host
    $found = Find-Ngrok
    if ($found) { Write-Good ('ngrok: installed (' + $found + ').') }
    else { Write-Note 'ngrok: winget could not install it. Only claude.ai needs it: install it from https://ngrok.com/downloads/windows (or the Microsoft Store) before you set up the tunnel.' }
}

# Builds into a side folder first, so a failed build leaves the working install exactly as it was.
function Publish-Waymark([string] $Repo) {
    $project = Join-Path $Repo 'src\Waymark.Host\Waymark.Host.csproj'
    $staging = Join-Path $DataDir 'app.new'
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    New-Item -ItemType Directory -Path $staging -Force | Out-Null

    Write-Step 'Building Waymark (the first time takes a minute or two)'
    Push-Location $Repo
    try {
        # Warnings are not errors here: a newer SDK may report warnings the project was not written against.
        # Out-Host keeps dotnet's own output out of this function's return value, which must be the staging path only.
        $sources = $script:BuildSources
        & dotnet publish $project -c Release -o $staging --nologo -v minimal -p:TreatWarningsAsErrors=false @sources | Out-Host
        $exitCode = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }

    if ($exitCode -ne 0) {
        Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
        throw 'The build failed. Nothing was changed: the installed version, if there is one, still works.'
    }

    return $staging
}

# The package holds the built program: it is copied into the same side folder a build would use.
function Copy-Package {
    foreach ($name in @('Waymark.Host.exe', 'Waymark.Host.dll', 'scripts\waymark.ps1')) {
        if (-not $From -or -not (Test-Path (Join-Path $From $name))) {
            throw ('The package in ' + $From + ' is not complete. Nothing was changed. Run: dotnet tool uninstall -g ' + $PackageId + ', then dotnet tool install -g ' + $PackageId + '.')
        }
    }

    $staging = Join-Path $DataDir 'app.new'
    Write-Step ('Copying Waymark ' + $PackageVersion)
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    try {
        Copy-Item $From $staging -Recurse -Force
        # This file marks a .NET tool; the installed copy is the program itself.
        Remove-Item (Join-Path $staging 'DotnetToolSettings.xml') -Force -ErrorAction SilentlyContinue
        Set-Content -Path (Join-Path $staging (Split-Path -Leaf $PackageFile)) -Value $PackageVersion -Encoding ASCII
    }
    catch {
        Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
        throw ('The files could not be copied: ' + $_.Exception.Message + ' Nothing was changed: the installed version, if there is one, still works.')
    }

    return $staging
}

# Programs that run from the tool's folder: the waymark command itself, and the bridges (waymark mcp) that MCP clients started.
function Get-ToolProcesses {
    $command = Join-Path $ToolsDir 'waymark.exe'
    $store = (Join-Path $ToolsDir ('.store\' + $PackageId.ToLowerInvariant())) + '\'
    return @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ($_.Path -eq $command -or $_.Path.StartsWith($store, [StringComparison]::OrdinalIgnoreCase)) })
}

# Gets the newest package and lets its own waymark command install it, so the new version's script does the work.
# Someone who runs a preview (1.0.0-rc.1) also gets newer previews, as the update notice says; everyone else gets releases only.
function Update-Package {
    Assert-Windows
    if ($null -eq (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'The dotnet command was not found. Install the .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0 and run this again.'
    }

    if ($WaitFor) { Wait-Process -Id $WaitFor -Timeout 30 -ErrorAction SilentlyContinue }
    foreach ($process in Get-ToolProcesses) {
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        $null = $process.WaitForExit(10000)
    }

    Write-Step ('Getting the newest ' + $PackageId + ' from nuget.org')
    $current = if ($PackageVersion) { $PackageVersion } elseif (Test-Path $PackageFile) { (Get-Content $PackageFile -Raw).Trim() } else { '' }
    $preview = @(if ($current.Contains('-')) { '--prerelease' })
    & dotnet tool update -g $PackageId @preview | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'The package could not be updated. Nothing was changed: the installed version still works.' }

    $tool = Join-Path $ToolsDir 'waymark.exe'
    if (-not (Test-Path $tool)) { throw ('The package was updated, but its command is not at ' + $tool + '. Run: waymark install') }
    & $tool install
    if ($LASTEXITCODE -ne 0) { throw 'The new version could not be installed; see the message above.' }
}

function New-Shortcut([string] $Path, [string] $Arguments, [string] $Description) {
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut($Path)
    $link.TargetPath = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $link.Arguments = $Arguments
    $link.WorkingDirectory = $DataDir
    $link.Description = $Description
    $link.WindowStyle = 7
    $link.IconLocation = $Exe + ',0'
    $link.Save()
}

# A task that runs as you when you sign in and restarts the program if it fails. If tasks cannot be created, the Startup folder does the same job.
function Register-Autostart {
    $argument = $HiddenArguments + ' "' + $InstalledScript + '" run'
    $user = $env:USERDOMAIN + '\' + $env:USERNAME
    try {
        $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $argument
        $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit (New-TimeSpan -Seconds 0)
        $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
        Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Description 'Starts Waymark when you sign in.' -Force | Out-Null
        if (Test-Path $StartupShortcut) { Remove-Item $StartupShortcut -Force }
        Write-Good 'Waymark will start when you sign in (scheduled task named Waymark).'
    }
    catch {
        Write-Note ('A scheduled task could not be created (' + $_.Exception.Message + '). Using the Startup folder instead.')
        New-Shortcut -Path $StartupShortcut -Arguments ($HiddenArguments + ' "' + $InstalledScript + '" run') -Description 'Starts Waymark when you sign in.'
        Write-Good 'Waymark will start when you sign in (shortcut in your Startup folder).'
    }
}

function Start-Waymark {
    if (Test-Up) { return }
    Assert-PortsFree
    if ($null -ne (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue)) {
        Start-ScheduledTask -TaskName $TaskName
    }
    else {
        Start-Process -FilePath 'powershell.exe' -ArgumentList ($HiddenArguments + ' "' + $InstalledScript + '" run') -WindowStyle Hidden
    }
}

function Show-Log {
    foreach ($name in @('host.err.log', 'host.log')) {
        $file = Join-Path $LogDir $name
        if ((Test-Path $file) -and ((Get-Item $file).Length -gt 0)) {
            Write-Host ('--- ' + $name + ' (last lines) ---') -ForegroundColor Yellow
            Get-Content $file -Tail 20
        }
    }
}

function Invoke-Install([bool] $Pull) {
    Assert-Windows

    if ($FromPackage) {
        Write-Step 'Checking ngrok'
        Install-Ngrok
    }
    else {
        $repo = Find-Repo
        Write-Step 'Checking the .NET 10 SDK, NuGet and ngrok'
        Install-Sdk
        Repair-NuGetSource $repo
        Install-Ngrok
    }

    if ($Pull) {
        Write-Step 'Getting the latest version'
        if ($null -eq (Get-Command git -ErrorAction SilentlyContinue)) { throw 'git is needed to update.' }
        & git -C $repo pull --ff-only
        if ($LASTEXITCODE -ne 0) { throw 'git pull did not finish cleanly (local changes?). Fix that and run update again.' }
    }

    New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
    $staging = if ($FromPackage) { Copy-Package } else { Publish-Waymark $repo }

    Write-Step 'Installing'
    $hadTunnel = (Get-WaymarkTunnelProcesses).Count -gt 0
    Stop-Waymark
    Remove-AppDir
    Move-Item $staging $AppDir

    $version = 'unknown'
    if ($FromPackage) {
        Copy-Item (Join-Path $AppDir 'scripts\waymark.ps1') $InstalledScript -Force
        if (Test-Path $RepoFile) { Remove-Item $RepoFile -Force }
        $version = $PackageVersion
    }
    else {
        Copy-Item (Join-Path $repo 'scripts\waymark.ps1') $InstalledScript -Force
        Set-Content -Path $RepoFile -Value $repo -Encoding ASCII
        if ($null -ne (Get-Command git -ErrorAction SilentlyContinue)) {
            $short = & git -C $repo rev-parse --short HEAD 2>$null
            if ($LASTEXITCODE -eq 0 -and $short) { $version = $short }
        }
    }
    Set-Content -Path $VersionFile -Value $version -Encoding ASCII

    Register-Autostart
    New-Shortcut -Path $MenuShortcut -Arguments ($HiddenArguments + ' "' + $InstalledScript + '" open') -Description 'Open Waymark'
    Write-Good 'Start menu shortcut added: Waymark.'

    Write-Step 'Starting Waymark'
    Start-Waymark
    if (-not (Wait-Up 90)) {
        Show-Log
        throw ('Waymark did not answer at ' + $AdminUrl + ' within 90 seconds. The last lines of its log are above (folder: ' + $LogDir + ').')
    }

    Write-Good ('Waymark is running at ' + $AdminUrl + ' (version ' + $version + ').')
    if ($hadTunnel) { Write-Good 'The ngrok tunnel was stopped for the update and Waymark starts it again by itself; the Setup page shows when it is online.' }
    Start-Process $AdminUrl
}

function Invoke-Uninstall {
    Write-Step 'Stopping Waymark'
    Stop-Waymark

    if ($null -ne (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue)) {
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    }
    foreach ($shortcut in @($MenuShortcut, $StartupShortcut)) {
        if (Test-Path $shortcut) { Remove-Item $shortcut -Force }
    }
    foreach ($path in @($AppDir, (Join-Path $DataDir 'app.new'))) {
        if (Test-Path $path) { Remove-Item $path -Recurse -Force }
    }
    foreach ($file in @($RepoFile, $VersionFile)) {
        if (Test-Path $file) { Remove-Item $file -Force }
    }
    Write-Good 'Waymark was removed.'

    if ($RemoveData) {
        $answer = Read-Host ('This deletes the database, the keys and every stored secret in ' + $DataDir + '. Type DELETE to continue')
        if ($answer -ceq 'DELETE') {
            Remove-Item $DataDir -Recurse -Force
            Write-Good 'Your data was deleted.'
            return
        }
        Write-Note 'Nothing was typed that matches, so your data was kept.'
    }

    if (Test-Path $InstalledScript) { Remove-Item $InstalledScript -Force }
    $removeHint = if ($FromPackage) { 'waymark uninstall --remove-data' } else { 'uninstall.cmd -RemoveData' }
    Write-Good ('Your data is kept in ' + $DataDir + ' (database, keys, secrets). Run ' + $removeHint + ' to delete it as well.')
    if ($FromPackage) { Write-Good ('To remove the waymark command too, run: dotnet tool uninstall -g ' + $PackageId) }
}

function Invoke-Open {
    if (-not (Test-Path $Exe)) { throw ('Waymark is not installed. ' + $InstallHint) }
    Start-Waymark
    if (-not (Wait-Up 60)) {
        Show-Log
        throw ('Waymark did not answer at ' + $AdminUrl + ' within 60 seconds.')
    }
    Start-Process $AdminUrl
}

# What the sign-in task runs. Only warnings, errors and the start-up lines reach the log, which keeps it small; the Live page is not affected.
function Invoke-Run {
    if (-not (Test-Path $Exe)) { throw ('Waymark is not installed. ' + $InstallHint) }
    New-Item -ItemType Directory -Path $LogDir -Force | Out-Null
    $out = Join-Path $LogDir 'host.log'
    $err = Join-Path $LogDir 'host.err.log'
    foreach ($file in @($out, $err)) {
        if (Test-Path $file) { Move-Item $file ($file -replace '\.log$', '.previous.log') -Force }
    }

    [Environment]::SetEnvironmentVariable('Logging__LogLevel__Default', 'Warning', 'Process')
    [Environment]::SetEnvironmentVariable('Logging__LogLevel__Microsoft.Hosting.Lifetime', 'Information', 'Process')

    $process = Start-Process -FilePath $Exe -WorkingDirectory $AppDir -NoNewWindow -PassThru -RedirectStandardOutput $out -RedirectStandardError $err
    $null = $process.Handle
    $process.WaitForExit()
    exit $process.ExitCode
}

function Show-Status {
    $installed = Test-Path $Exe
    Write-Host ('Installed:   ' + $(if ($installed) { 'yes' } else { 'no' }))
    if (Test-Path $VersionFile) { Write-Host ('Version:     ' + (Get-Content $VersionFile -Raw).Trim()) }
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    $autostart = if ($null -ne $task) { 'scheduled task (' + $task.State + ')' } elseif (Test-Path $StartupShortcut) { 'Startup folder' } else { 'none' }
    Write-Host ('Autostart:   ' + $autostart)
    Write-Host ('Running:     ' + $(if (Test-Up) { 'yes, at ' + $AdminUrl } else { 'no' }))
    Write-Host ('Data folder: ' + $DataDir)
}

try {
    switch ($Command) {
        'install' { Invoke-Install $false }
        'update' { if ($FromPackage) { Update-Package } else { Invoke-Install $true } }
        'uninstall' { Invoke-Uninstall }
        'start' {
            if (-not (Test-Path $Exe)) { throw ('Waymark is not installed. ' + $InstallHint) }
            Start-Waymark
            if (-not (Wait-Up 60)) { Show-Log; throw 'Waymark did not answer within 60 seconds.' }
            Write-Good ('Waymark is running at ' + $AdminUrl)
        }
        'stop' { Stop-Waymark; Write-Good 'Waymark was stopped.' }
        'open' { Invoke-Open }
        'status' { Show-Status }
        'run' { Invoke-Run }
    }
}
catch {
    Write-Host ''
    Write-Host ('Waymark: ' + $_.Exception.Message) -ForegroundColor Red
    # An update started by the waymark command has a window of its own, which would close before the message can be read.
    if ($WaitFor) { $null = Read-Host 'Press Enter to close this window' }
    exit 1
}
