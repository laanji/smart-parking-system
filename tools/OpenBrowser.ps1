param([switch]$Background)

# Run the readiness check separately so the server keeps its normal console.
if ($Background) {
    Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -WindowStyle Hidden -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"{0}"' -f $PSCommandPath)
    )
    exit
}

$url = 'http://localhost:5080'
$chromePaths = @(
    (Join-Path $env:ProgramFiles 'Google\Chrome\Application\chrome.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Google\Chrome\Application\chrome.exe'),
    (Join-Path $env:LOCALAPPDATA 'Google\Chrome\Application\chrome.exe')
)
$chrome = $chromePaths | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
$logPath = Join-Path (Split-Path $PSScriptRoot -Parent) '.local\browser-launch.log'

function Write-LaunchError([string]$message) {
    New-Item -ItemType Directory -Path (Split-Path $logPath -Parent) -Force | Out-Null
    Set-Content -LiteralPath $logPath -Value $message -Encoding UTF8
}

if (-not $chrome) {
    Write-LaunchError "Google Chrome was not found. Open $url manually."
    exit 1
}

$deadline = [DateTime]::UtcNow.AddMinutes(2)
while ([DateTime]::UtcNow -lt $deadline) {
    try {
        $response = Invoke-WebRequest -Uri $url -Method Head -UseBasicParsing -TimeoutSec 2 -ErrorAction Stop
        if ($response.StatusCode -eq 200) {
            Start-Process -FilePath $chrome -ArgumentList @('--new-tab', $url)
            exit 0
        }
    } catch {
        # Building and database initialization may take a few seconds.
    }
    Start-Sleep -Milliseconds 500
}
Write-LaunchError "The server did not become ready within two minutes. Check the server console, then open $url manually."
exit 1
