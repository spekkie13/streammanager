# Logs the bot in to YouTube and writes the refresh token into the bot's Settings/YouTube.json.
# Run this yourself in a normal terminal. Needs an OAuth client of type "Desktop app" from a Google
# Cloud project that has the "YouTube Data API v3" enabled.

$ErrorActionPreference = 'Stop'

# --- locate Settings exactly the way BotPaths.BaseDir does ---
$baseDir = $env:BOT_BASE_DIR
if ([string]::IsNullOrWhiteSpace($baseDir)) {
    $baseDir = Join-Path ([Environment]::GetFolderPath('Desktop')) 'SpekkieTwitchBot'
}
$file = Join-Path $baseDir 'Settings\YouTube.json'
if (-not (Test-Path (Split-Path $file -Parent))) { throw "Settings folder not found under $baseDir" }

$settings = if (Test-Path $file) { Get-Content $file -Raw | ConvertFrom-Json } else { New-Object PSObject }

if ([string]::IsNullOrWhiteSpace($settings.ClientId) -or [string]::IsNullOrWhiteSpace($settings.ClientSecret)) {
    $id = (Read-Host 'Client ID').Trim()
    $secure = Read-Host 'Client secret' -AsSecureString
    $secret = (New-Object Net.NetworkCredential('', $secure)).Password.Trim()
    $settings | Add-Member -NotePropertyName ClientId     -NotePropertyValue $id     -Force
    $settings | Add-Member -NotePropertyName ClientSecret -NotePropertyValue $secret -Force
}
if ($null -eq $settings.MinimumWatchMinutes) {
    $settings | Add-Member -NotePropertyName MinimumWatchMinutes -Force `
        -NotePropertyValue ([pscustomobject]@{ '!sr' = 15; '!basereview' = 30; '!hydrate' = 10 })
}

$redirectUri = 'http://127.0.0.1:4203'
$authUrl = 'https://accounts.google.com/o/oauth2/v2/auth?response_type=code&access_type=offline&prompt=select_account%20consent' +
    '&client_id='    + [uri]::EscapeDataString($settings.ClientId) +
    '&scope='        + [uri]::EscapeDataString('https://www.googleapis.com/auth/youtube.force-ssl') +
    '&redirect_uri=' + [uri]::EscapeDataString($redirectUri)

Write-Host ''
Write-Host 'Opening browser. Pick the YouTube channel you stream on, then allow access.'
Write-Host 'The page will fail to load afterwards - that is expected.'
Write-Host 'Copy the WHOLE address bar URL (it contains code=...) and paste it below.'
Write-Host ''
Write-Host $authUrl
Start-Process $authUrl

$pasted = (Read-Host 'Paste the redirect URL').Trim()
if ($pasted -match '[?&]error=([^&]+)') { throw "Google returned error: $($matches[1])" }
if ($pasted -notmatch '[?&]code=([^&]+)') { throw 'No authorization code found.' }
$code = [uri]::UnescapeDataString($matches[1])

$token = Invoke-RestMethod -Method Post -Uri 'https://oauth2.googleapis.com/token' -Body @{
    client_id = $settings.ClientId; client_secret = $settings.ClientSecret
    code = $code; redirect_uri = $redirectUri; grant_type = 'authorization_code'
}
if ([string]::IsNullOrWhiteSpace($token.refresh_token)) { throw 'No refresh token in the response.' }

$settings | Add-Member -NotePropertyName RefreshToken -NotePropertyValue $token.refresh_token -Force

# WriteAllText with a BOM-less encoder - Out-File -Encoding utf8 emits a BOM on PS 5.1.
[IO.File]::WriteAllText($file, ($settings | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))

Write-Host "Done. Login saved to $file. Restart the bot." -ForegroundColor Green
