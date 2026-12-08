#Requires -Version 7
<#
.SYNOPSIS
    Runs VE Ops against a throwaway test database, so nothing here touches real team data.

.DESCRIPTION
    Starts the Web app (http://localhost:5158) and the Worker, each in its own window, on a separate
    SQLite file and Data Protection key ring (the same two paths appsettings.Test.json names):

        vesessionmanager.test.db
        .dataprotection-keys.test/

    Both are git-ignored and live in the repository root, beside the normal dev database
    (vesessionmanager.db), which this script never opens.

    The environment is Development, because that is the only one whose startup seeders run. A fresh
    database therefore gets the fake team WX0MIK (ExamTools team code WX0MIK) and four sign-in
    accounts: sysadmin@, teamadmin@, sessionmanager@ and teamlead@example.com. The shared dev password
    is in docs/admin-auth.md. No team has any ExamTools, Zoom, Discord, Square or email credentials,
    so nothing external is called and no email leaves the machine.

    The two switches below are the only things that change data. Stop the normal dev server first:
    both want port 5158.

.PARAMETER Reset
    Deletes the test database and test key ring before starting, so the next start is a fresh seed.
    Only those two paths are ever deleted. Refuses to run while the files are in use.

.PARAMETER WebOnly
    Skips the Worker. Enough for booking pages and approvals; the Worker is what sends booking emails
    and marks old requests expired.

.EXAMPLE
    pwsh scripts/Start-TestSite.ps1

.EXAMPLE
    pwsh scripts/Start-TestSite.ps1 -Reset
#>
[CmdletBinding()]
param(
    [switch]$Reset,
    [switch]$WebOnly
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$dbPath = Join-Path $repoRoot 'vesessionmanager.test.db'
$keyRing = Join-Path $repoRoot '.dataprotection-keys.test'

$listener = Get-NetTCPConnection -LocalPort 5158 -State Listen -ErrorAction SilentlyContinue
if ($listener) {
    throw "Port 5158 is already in use (process id $($listener.OwningProcess)). Stop that server first; this script does not stop anything it did not start."
}

if ($Reset) {
    foreach ($path in @($dbPath, "$dbPath-shm", "$dbPath-wal")) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Force
            Write-Host "Deleted $path"
        }
    }
    if (Test-Path -LiteralPath $keyRing) {
        Remove-Item -LiteralPath $keyRing -Recurse -Force
        Write-Host "Deleted $keyRing"
    }
}

# Inherited by both child windows. Absolute paths, so the working directory cannot change which
# database is opened. The key ring and database are a pair: a database written under one key ring is
# unreadable under another, so they are only ever reset together.
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:DOTNET_ENVIRONMENT = 'Development'
$env:ConnectionStrings__DefaultConnection = "Data Source=$($dbPath -replace '\\', '/')"
$env:DataProtection__KeyRingPath = $keyRing -replace '\\', '/'
$env:ASPNETCORE_URLS = 'http://localhost:5158'

Write-Host "Test database : $dbPath"
Write-Host "Key ring      : $keyRing"
Write-Host 'Site          : http://localhost:5158   (booking page: /Book/WX0MIK)'

# The Web app first: it applies migrations and seeds on start, and the Worker should find a database
# that already exists rather than racing it to create one.
Start-Process pwsh -WorkingDirectory $repoRoot -ArgumentList @(
    '-NoExit', '-Command',
    "`$Host.UI.RawUI.WindowTitle = 'VE Ops TEST - Web'; dotnet run --project src/VeOps.Web --no-launch-profile")

if (-not $WebOnly) {
    Start-Sleep -Seconds 15
    Start-Process pwsh -WorkingDirectory $repoRoot -ArgumentList @(
        '-NoExit', '-Command',
        "`$Host.UI.RawUI.WindowTitle = 'VE Ops TEST - Worker'; dotnet run --project src/VeOps.Worker --no-launch-profile")
}
