# Joins the BACnet/SC hub of bacnet-sim with bacnet-cli. Run by the build on Windows, Linux and macOS,
# which each have their own TLS and key storage. -Simulator is a copy of github.com/stevereids/bacnet-sim.
param([Parameter(Mandatory)] [string] $Simulator, [Parameter(Mandatory)] [string] $Cli)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$main = Join-Path (Resolve-Path $Simulator) 'src/main.js'
$cli = (Resolve-Path $Cli).Path
$dir = Join-Path ([IO.Path]::GetTempPath()) "sc-test-$PID"
New-Item -ItemType Directory $dir | Out-Null
Push-Location $dir
'{}' | Set-Content sim.json
node $main --config sim.json --sc-make-certs --sc-names localhost
node $main --config sim.json --sc-make-node browser
$certs = Join-Path $dir 'sc-certs'
$password = 'test-password'
$own = [Security.Cryptography.X509Certificates.X509Certificate2]::CreateFromPemFile("$certs/browser.crt", "$certs/browser.key")
[IO.File]::WriteAllBytes("$certs/browser.pfx", $own.Export('Pfx', $password))

$hub = Start-Process node -PassThru -NoNewWindow -RedirectStandardOutput hub.log -RedirectStandardError hub-errors.log `
    -ArgumentList "`"$main`"", '--config', 'sim.json', '--state', 'state.json', '--sc-hub', '--sc-port', '4443'
$settings = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'BacnetBrowser/settings.json'
try {
    Start-Sleep -Seconds 5
    function Find([string] $what, [string[]] $options) {
        $text = (& $cli @options devices 2>&1 | Out-String)
        if ($text -notmatch 'primary hub' -or $text -notmatch 'Device 1001') { throw "${what}: the simulator's devices were not found.`n$text" }
        "${what}: ok"
    }

    Find 'PEM certificate and key' @('--sc-hub', 'wss://localhost:4443', '--sc-cert', "$certs/browser.crt", '--sc-key', "$certs/browser.key", '--sc-ca', "$certs/ca.crt")

    & $cli --sc-hub wss://localhost:4443 --sc-cert "$certs/browser.pfx" --sc-pass $password --sc-ca "$certs/ca.cer" save
    $saved = Get-Content $settings -Raw
    if ($saved.Contains($password)) { throw 'The password was saved in plain text' }
    if ($IsWindows) {
        if (-not ($saved | ConvertFrom-Json).ScPasswordProtected) { throw 'The password was not saved' }
        Find 'PFX certificate with a saved password' @()
    }
    else { Find 'PFX certificate' @('--sc-pass', $password) } # only Windows keeps the password

    $refused = (& $cli --sc-hub wss://localhost:4443 --sc-ca "$certs/browser.crt" devices 2>&1 | Out-String)
    if ($refused -notmatch 'not in the CA certificate file') { throw "A hub from an unknown CA was not refused.`n$refused" }
    'Hub from an unknown CA: refused'
}
catch {
    Get-Content hub.log, hub-errors.log -ErrorAction SilentlyContinue | Select-Object -Last 40
    throw
}
finally {
    Stop-Process -Id $hub.Id -ErrorAction SilentlyContinue
    Remove-Item $settings -ErrorAction SilentlyContinue
    Pop-Location
}
exit 0 # the last command run was meant to fail
