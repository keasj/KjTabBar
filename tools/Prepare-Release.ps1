param([Parameter(Mandatory=$true)][ValidatePattern('^\d+\.\d+\.\d+\.\d+$')][string]$Version)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$destination = Join-Path $root "artifacts/releases/v$Version"
$staging = Join-Path $root ("artifacts/package-validation/" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $staging | Out-Null
$installer = New-Object -ComObject WindowsInstaller.Installer
$expectedMsiVersion = ($Version.Split('.')[0..2] -join '.')
$payloads = @{}

function Get-MsiProperty($database, [ValidateSet('ProductVersion','ProductLanguage')][string]$name) {
    $view = $database.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property``='$name'")
    $record = $null
    try {
        [void]$view.Execute()
        $record = $view.Fetch()
        if ($record) { return $record.StringData(1) }
    } finally {
        if ($record) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($record) }
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    }
}

try {
    foreach ($language in @('ja','en')) {
        $folder = if ($language -eq 'ja') { 'Release' } else { 'Release_en' }
        $source = Join-Path $root "Setup/$folder"
        $msi = Join-Path $source 'Setup.msi'
        $launcher = Join-Path $source 'setup.exe'
        $bytes = [IO.File]::ReadAllBytes($launcher)
        $embedded = [Text.Encoding]::UTF8.GetString($bytes) + [Text.Encoding]::Unicode.GetString($bytes)
        if ($embedded -notmatch 'Name="Setup\.msi"') { throw "Unexpected launcher MSI name: $launcher" }
        $db = $installer.OpenDatabase($msi, 0)
        try {
            if ((Get-MsiProperty $db 'ProductVersion') -ne $expectedMsiVersion) { throw "Wrong MSI version: $msi" }
            $expectedLanguage = if ($language -eq 'ja') { '1041' } else { '1033' }
            if ((Get-MsiProperty $db 'ProductLanguage') -ne $expectedLanguage) { throw "Wrong MSI language: $msi" }
        } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($db) }
        $extract = Join-Path $staging $language
        $log = Join-Path $staging "$language.log"
        $process = Start-Process msiexec.exe -ArgumentList @('/a',('"'+$msi+'"'),'/qn',('TARGETDIR="'+$extract+'"'),'/l*v',('"'+$log+'"')) -PassThru -WindowStyle Hidden
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "MSI extraction failed ($($process.ExitCode)): $log" }
        $payload = @(Get-ChildItem $extract -Recurse -Filter KjTabBar.exe)
        if ($payload.Count -ne 1 -or $payload[0].VersionInfo.FileVersion -ne $Version) { throw "Wrong payload version: $msi" }
        if (!(Test-Path -LiteralPath ($payload[0].FullName + '.config') -PathType Leaf)) {
            throw "Missing payload config ($language): $msi"
        }
        $payloads[$language] = $payload[0].FullName
        $package = Join-Path $staging "$language-package"
        New-Item -ItemType Directory -Force $package | Out-Null
        Copy-Item $msi (Join-Path $package 'Setup.msi')
        Copy-Item $launcher (Join-Path $package 'setup.exe')
        Copy-Item (Join-Path $root 'LICENSE') $package
    }
} finally { [Runtime.InteropServices.Marshal]::ReleaseComObject($installer) | Out-Null }
$candidate = Join-Path $staging 'release'
New-Item -ItemType Directory -Path $candidate | Out-Null
foreach ($language in @('ja','en')) {
    $package = Join-Path $staging "$language-package"
    $target = Join-Path $candidate $language
    New-Item -ItemType Directory -Force $target | Out-Null
    Copy-Item (Join-Path $package '*') $target -Force
    Compress-Archive -Path (Join-Path $package '*') -DestinationPath (Join-Path $candidate "KjTabBar-v$Version-$language.zip") -Force
    Write-Output "$language payload SHA256=$((Get-FileHash $payloads[$language]).Hash)"
}
Copy-Item $payloads['en'] (Join-Path $candidate 'KjTabBar.exe') -Force
Copy-Item ($payloads['en'] + '.config') (Join-Path $candidate 'KjTabBar.exe.config') -Force
Copy-Item (Join-Path $root 'LICENSE') $candidate -Force
$manifest = Get-ChildItem $candidate -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object {
    (Get-FileHash $_.FullName).Hash + '  ' + $_.FullName.Substring($candidate.Length + 1)
}
[IO.File]::WriteAllLines((Join-Path $candidate 'SHA256SUMS.txt'), $manifest, [Text.UTF8Encoding]::new($false))
# Serialize only the final directory switch. Keep the previous generation intact in staging.
$releaseRoot = [IO.Directory]::CreateDirectory((Split-Path -Parent $destination)).FullName
$publishLock = [IO.FileStream]::new((Join-Path $releaseRoot "v$Version.lock"), [IO.FileMode]::OpenOrCreate,
    [IO.FileAccess]::ReadWrite, [IO.FileShare]::None, 1, [IO.FileOptions]::DeleteOnClose)
try {
    $previous = Join-Path $staging 'previous-release'
    $hadPrevious = [IO.Directory]::Exists($destination)
    if ($hadPrevious) { [IO.Directory]::Move($destination, $previous) }
    try { [IO.Directory]::Move($candidate, $destination) }
    catch {
        if ($hadPrevious) { [IO.Directory]::Move($previous, $destination) }
        throw
    }
} finally { $publishLock.Dispose() }
Write-Output "Release package: $destination"
