# Makes the permanent signing key for PC Remote releases. Run it once:
#   powershell -ExecutionPolicy Bypass -File tools\make-release-key.ps1
# It asks you for a password, creates the key in %USERPROFILE%\keys and writes mobile\android\key.properties
# (which tells the build where the key is). Neither file is ever uploaded: .gitignore blocks both.
# The same key signs the Android app and the update file (latest.json) that the apps check.
$ErrorActionPreference = 'Stop'
$root  = Split-Path -Parent $PSScriptRoot
$props = Join-Path $root 'mobile\android\key.properties'
$dir   = Join-Path $env:USERPROFILE 'keys'
$store = Join-Path $dir 'pcremote-release.jks'

if (Test-Path $props) { Write-Host "A key is already set up ($props). Nothing changed."; exit 1 }
if (Test-Path $store) { Write-Host "$store already exists. Nothing changed: move it away first if you really want a new key."; exit 1 }

$keytool = Get-ChildItem 'C:\Program Files\Microsoft\jdk-*\bin\keytool.exe', 'C:\Program Files\Android\Android Studio\jbr\bin\keytool.exe', 'C:\Program Files\Java\*\bin\keytool.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $keytool) { Write-Host "keytool (part of Java) wasn't found."; exit 1 }

Write-Host "Choose a password for the signing key (at least 8 characters). Save it in your password manager."
while ($true) {
    $a = Read-Host 'Password' -AsSecureString
    $b = Read-Host 'Same password again' -AsSecureString
    $pa = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($a))
    $pb = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($b))
    if ($pa -ne $pb) { Write-Host "They don't match. Try again."; continue }
    if ($pa.Length -lt 8) { Write-Host "Too short. Try again."; continue }
    if ($pa.Contains('\') -or $pa.Contains('#') -or $pa.Contains('=')) { Write-Host 'Please avoid \ # = in it. Try again.'; continue }
    break
}

New-Item -ItemType Directory -Force $dir | Out-Null
$env:PCREMOTE_KEYPASS = $pa
& $keytool.FullName -genkeypair -keystore $store -storetype PKCS12 -alias pcremote -keyalg RSA -keysize 2048 -validity 10000 `
    -dname 'CN=PC Remote' -storepass:env PCREMOTE_KEYPASS -keypass:env PCREMOTE_KEYPASS
$ok = $LASTEXITCODE -eq 0
Remove-Item Env:PCREMOTE_KEYPASS
if (-not $ok) { Write-Host 'keytool failed. Nothing was set up.'; exit 1 }

$fwd = $store.Replace('\', '/')
@("storeFile=$fwd", "storePassword=$pa", "keyAlias=pcremote", "keyPassword=$pa") | Set-Content -Encoding ascii $props
$pa = $pb = $null

Write-Host ''
Write-Host 'Done. The signing key is ready:'
Write-Host "  $store"
Write-Host 'Back it up now: copy that file to Google Drive (or a USB stick), and keep the password in your password manager.'
Write-Host 'If the file or the password is lost, phones can never update PC Remote again without uninstalling it.'
Start-Process explorer.exe $dir
