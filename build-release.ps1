param(
    [string]$Version = "2.1.3.0",
    [string]$RepoSlug = "ZiadSenior/JellyCord"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dotnet = Join-Path $root ".dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) {
    $dotnet = "dotnet"
}

$dist = Join-Path $root "dist"
$stage = Join-Path $dist "stage"
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null

& $dotnet publish (Join-Path $root "src\Jellyfin.Plugin.DiscordRpc\Jellyfin.Plugin.DiscordRpc.csproj") -c Release -o $stage
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$dll = Join-Path $stage "Jellyfin.Plugin.DiscordRpc.dll"
$zipName = "jellyfin-discord-rpc_$Version.zip"
$zipPath = Join-Path $dist $zipName
Compress-Archive -Path $dll -DestinationPath $zipPath -Force

$md5 = (Get-FileHash -Path $zipPath -Algorithm MD5).Hash.ToLowerInvariant()
$timestamp = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")

$manifest = @(
    @{
        guid = "d4c0a9e2-7b31-4f88-9c5d-2e6a1b8f0471"
        name = "JellyCord"
        imageUrl = "https://raw.githubusercontent.com/$RepoSlug/main/assets/logo.png"
        description = "Show what users are watching on Discord Rich Presence across all Jellyfin clients using official Discord Social SDK OAuth2, with Admin Dashboard and Plugin Pages support."
        overview = "Server-side Discord Rich Presence via official Discord Social SDK OAuth2, with per-user Plugin Pages support."
        owner = "ZiadSenior"
        category = "General"
        versions = @(
            @{
                version = $Version
                changelog = "Release v$Version for Jellyfin 12.4.0 with Discord Social SDK OAuth2, Admin Dashboard, and optional Plugin Pages support."
                targetAbi = "12.4.0.0"
                sourceUrl = "https://github.com/$RepoSlug/releases/download/v$Version/$zipName"
                checksum = $md5
                timestamp = $timestamp
            }
        )
    }
)

$manifestJson = ConvertTo-Json -InputObject @($manifest) -Depth 6
[System.IO.File]::WriteAllText((Join-Path $root "manifest.json"), $manifestJson + "`n", [System.Text.UTF8Encoding]::new($false))

Write-Host "Packaged: $zipPath"
Write-Host "MD5: $md5"
Write-Host "Updated: $(Join-Path $root 'manifest.json')"
