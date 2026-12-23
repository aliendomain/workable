#requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Candidate)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/..").Path
$commit=git -C $root rev-parse HEAD
$verify="$PSScriptRoot/Packages.ps1"
& $verify -Mode Verify -Output $Candidate -Commit $commit
$copy=Join-Path ([IO.Path]::GetTempPath()) "WorkablePromotion-$([guid]::NewGuid().ToString('N'))"
function Assert-Rejected([string]$Reason,[string]$Expected,[hashtable]$Arguments=@{}){
    try { & $verify -Mode Verify -Output $copy @Arguments }
    catch {
        if($_.Exception.Message -notlike $Expected){throw}
        Write-Host "Rejected $Reason"
        return
    }
    throw "Accepted $Reason"
}
New-Item -ItemType Directory -Path $copy |Out-Null
try {
    Copy-Item "$Candidate/*.nupkg","$Candidate/manifest.json" -Destination $copy
    Assert-Rejected 'wrong revision' 'Package identity*' @{Commit=('f'*40)}
    Assert-Rejected 'wrong version' 'Version mismatch' @{Version='0.0.0'}
    $item=Get-ChildItem "$copy/*.nupkg"|Select-Object -First 1
    $archive=[IO.Compression.ZipFile]::Open($item.FullName,'Update')
    try { $null=$archive.CreateEntry('modified.txt') } finally { $archive.Dispose() }
    Assert-Rejected 'modified archive' 'Package identity*'
    Remove-Item -LiteralPath $item.FullName
    Assert-Rejected 'incomplete package set' 'Package set*'
} finally { Remove-Item -LiteralPath $copy -Recurse }
