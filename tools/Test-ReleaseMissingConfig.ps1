param(
    [Parameter(Mandatory=$true)][string]$SetupDirectory,
    [Parameter(Mandatory=$true)][string]$Version
)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $SetupDirectory).Path
$temp = [IO.Path]::GetTempPath()
$fixture = Join-Path $temp ('KjtbMissingConfig-' + [guid]::NewGuid().ToString('N'))
try {
    $tools = New-Item -ItemType Directory -Path (Join-Path $fixture 'tools') -Force
    Copy-Item (Join-Path $PSScriptRoot 'Prepare-Release.ps1') $tools.FullName
    Copy-Item (Join-Path (Split-Path -Parent $PSScriptRoot) 'LICENSE') $fixture
    $installer = New-Object -ComObject WindowsInstaller.Installer
    foreach ($name in 'Release','Release_en') {
        $folder = New-Item -ItemType Directory -Path (Join-Path $fixture "Setup/$name") -Force
        Copy-Item (Join-Path $source 'Setup.msi') $folder.FullName
        Copy-Item (Join-Path $source 'setup.exe') $folder.FullName
        # A single input installer supplies both fixtures. Set only the test copy's language metadata.
        $language = if ($name -eq 'Release') { '1041' } else { '1033' }
        $db = $installer.OpenDatabase((Join-Path $folder.FullName 'Setup.msi'), 1)
        $view = $db.OpenView("UPDATE ``Property`` SET ``Value``='$language' WHERE ``Property``='ProductLanguage'")
        try { $view.Execute(); $view.Close(); $db.Commit() }
        finally {
            [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
            [void][Runtime.InteropServices.Marshal]::ReleaseComObject($db)
        }
    }

    $prepare = Join-Path $tools.FullName 'Prepare-Release.ps1'
    & $prepare -Version $Version | Out-Null
    $releasePath = Join-Path $fixture "artifacts/releases/v$Version"
    $manifest = Join-Path $releasePath 'SHA256SUMS.txt'
    $oldManifest = (Get-FileHash -LiteralPath $manifest).Hash
    [IO.File]::AppendAllText((Join-Path $fixture 'LICENSE'), 'fixture generation 2')
    $locked = [IO.File]::Open((Join-Path $releasePath 'KjTabBar.exe.config'), 'Open', 'Read', 'None')
    $published = $false
    try {
        try { & $prepare -Version $Version | Out-Null; $published = $true }
        catch [System.IO.IOException] { }
    } finally { $locked.Dispose() }
    if (!$published -and (Get-FileHash -LiteralPath $manifest).Hash -ne $oldManifest) {
        throw 'Failed republish replaced the previous manifest.'
    }
    foreach ($line in Get-Content -LiteralPath $manifest) {
        $hash, $name = $line -split '  ', 2
        if ((Get-FileHash -LiteralPath (Join-Path $releasePath $name)).Hash -ne $hash) {
            throw "Republish left a mixed release at $name."
        }
    }
    # Retry after releasing the lock and require the complete new generation.
    & $prepare -Version $Version | Out-Null
    if ((Get-FileHash -LiteralPath $manifest).Hash -eq $oldManifest -or
        (Get-FileHash (Join-Path $releasePath 'LICENSE')).Hash -ne (Get-FileHash (Join-Path $fixture 'LICENSE')).Hash) {
        throw 'Retry did not publish the new release.'
    }
    $currentManifest = (Get-FileHash -LiteralPath $manifest).Hash

    foreach ($language in 'ja','en') {
        $subdir = if ($language -eq 'ja') { 'Release' } else { 'Release_en' }
        $testMsi = Join-Path $fixture "Setup/$subdir/Setup.msi"
        $backup = Join-Path $fixture "$language-original.msi"
        Copy-Item -LiteralPath $testMsi -Destination $backup
        # Rename only the extracted config in the fixture MSI. Its cabinet and EXE stay valid.
        $db = $installer.OpenDatabase($testMsi, 1)
        $view = $db.OpenView('SELECT `File`,`FileName` FROM `File`')
        try {
            $view.Execute()
            $found = $false
            while ($record = $view.Fetch()) {
                if (($record.StringData(2) -split '\|')[-1] -eq 'KjTabBar.exe.config') {
                    $record.StringData(2) = 'test.cfg'
                    $view.Modify(2, $record)
                    $found = $true
                    break
                }
            }
            if (!$found) { throw 'Fixture setup is missing its config entry.' }
            $view.Close()
            $db.Commit()
        } finally {
            if ($record) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($record) }
            foreach ($com in @($view,$db)) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($com) }
        }

        $output = New-Object 'System.Collections.Generic.List[string]'
        try {
            & (Join-Path $tools.FullName 'Prepare-Release.ps1') -Version $Version | ForEach-Object { $output.Add($_) }
            throw 'Packaging accepted a missing config.'
        } catch {
            if ($_.Exception.Message -ne "Missing payload config (${language}): $testMsi") { throw }
        }
        if (($output -like 'Release package:*') -or ((Get-FileHash -LiteralPath $manifest).Hash -ne $currentManifest)) {
            throw 'Incomplete package reported as complete.'
        }
        Copy-Item -LiteralPath $backup -Destination $testMsi -Force
        Write-Output "$language missing config rejected before publication."
    }
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)

    Copy-Item (Join-Path $fixture 'Setup/Release/Setup.msi') (Join-Path $folder.FullName 'Setup.msi') -Force
    try {
        & $prepare -Version $Version | Out-Null
        throw 'English package accepted a Japanese MSI.'
    } catch {
        if ($_.Exception.Message -notlike 'Wrong MSI language:*') { throw }
    }
    if ((Get-FileHash -LiteralPath $manifest).Hash -ne $currentManifest) { throw 'Wrong-language release published.' }
    Write-Output 'Republish consistency, retry, and MSI language checks passed.'
} finally {
    if (Test-Path -LiteralPath $fixture) {
        $resolved = (Resolve-Path -LiteralPath $fixture).Path
        if ([IO.Path]::GetDirectoryName($resolved) -ne $temp.TrimEnd('\') -or
            [IO.Path]::GetFileName($resolved) -notmatch '^KjtbMissingConfig-[0-9a-f]{32}$') { throw 'Unexpected fixture path.' }
        # Release transient MSI automation objects created inside Prepare-Release before cleanup.
        [GC]::Collect()
        [GC]::WaitForPendingFinalizers()
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
