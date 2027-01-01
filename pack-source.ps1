param(
    [string]$OutputName = "RouterFirmwareInstaller-source-$(Get-Date -Format 'yyyyMMdd-HHmmss').zip",
    [string]$OutputDir = "dist",
    [switch]$UseGitArchive
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $PSScriptRoot).Path
$outDirPath = Join-Path $root $OutputDir
$null = New-Item -ItemType Directory -Path $outDirPath -Force
$zipPath = Join-Path $outDirPath $OutputName
$shaPath = "$zipPath.sha256"

if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
if (Test-Path -LiteralPath $shaPath) { Remove-Item -LiteralPath $shaPath -Force }

$excludedDirs = @('.git', '__pycache__', '.build', 'dist')
$excludedExtensions = @('.pyc', '.pyo', '.tmp', '.part')

if ($UseGitArchive) {
    Push-Location $root
    try {
        git archive --format=zip --output="$zipPath" HEAD
        if ($LASTEXITCODE -ne 0) { throw "git archive failed with exit code $LASTEXITCODE." }
    }
    finally { Pop-Location }
}
else {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $files = Get-ChildItem -LiteralPath $root -Recurse -File -Force
        foreach ($file in $files) {
            $rel = $file.FullName.Substring($root.Length).TrimStart('\', '/')
            $parts = $rel -split '[\\/]'

            $skip = $false
            foreach ($dir in $excludedDirs) {
                if ($parts -contains $dir) { $skip = $true; break }
            }
            if ($skip) { continue }
            if ($excludedExtensions -contains $file.Extension.ToLowerInvariant()) { continue }
            if ($file.Name -eq 'catalog.tmp') { continue }

            $entryName = ($rel -replace '\\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, $file.FullName, $entryName, [System.IO.Compression.CompressionLevel]::Optimal
            ) | Out-Null
        }
    }
    finally {
        $archive.Dispose()
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$check = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $bad = $check.Entries | Where-Object {
        $p = $_.FullName -split '/'
        ($p -contains '.git') -or ($p -contains '__pycache__') -or ($p -contains '.build') -or ($p -contains 'dist')
    }
    if ($bad) {
        $names = ($bad | Select-Object -First 5 -ExpandProperty FullName) -join ', '
        throw "Self-check failed. Forbidden entries found in zip: $names"
    }
    $count = $check.Entries.Count
}
finally {
    $check.Dispose()
}

$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $OutputName" | Set-Content -LiteralPath $shaPath -Encoding ASCII

Write-Host "Clean source zip created: $zipPath" -ForegroundColor Green
Write-Host "Entries: $count"
Write-Host "SHA-256: $hash"
Write-Host "Checksum file: $shaPath"
