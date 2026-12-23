#requires -Version 7.2
[CmdletBinding()]
param([ValidateSet('Local','Candidate','Verify')][string]$Mode='Local',
      [string]$Output,[string]$Commit,[string]$Version,[switch]$Offline)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root=(Resolve-Path "$PSScriptRoot/..").Path
$release=([xml](Get-Content "$root/Directory.Build.props" -Raw)).SelectSingleNode('//PackageVersion').InnerText
if(!$Version){$Version=$release}
if($Version -cne $release -or $release -notmatch '^\d+\.\d+\.\d+$'){throw 'Version mismatch'}
if(!$Commit){$Commit=git -C $root rev-parse HEAD}
if($Commit -cnotmatch '^[0-9a-f]{40}$'){throw 'Missing commit'}
if($Mode -eq 'Local') {
    $Version+="-local.$([DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff'))"
    if(!$Output){$Output=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "Workable/feed/$Version"}
}
if(!$Output){throw 'Choose a package directory'}
$Output=[IO.Path]::GetFullPath($Output)
$notes="$root/releases/$release.md"
if(!(Test-Path $notes) -or !(Select-String -SimpleMatch "releases/$release.md" "$root/CHANGELOG.md" -Quiet)){throw 'Missing release notes or link'}
$solution=[xml](Get-Content "$root/Workable.slnx" -Raw)
$projects=@($solution.SelectNodes('//Project')|ForEach-Object {$_.Path}|Where-Object {
    ($_ -like 'packages/*' -or $_ -like 'apps/tools/*') -and
    (Get-Content "$root/$_" -Raw) -notmatch '<IsPackable>false</IsPackable>'
} |Sort-Object)
$expected=@($projects|ForEach-Object {[IO.Path]::GetFileNameWithoutExtension($_)})
$tool='Workable.WorkOS.Development'
if($expected -notcontains 'Workable.WorkOS' -or $expected -notcontains $tool){throw 'Missing WorkOS packages'}
function Invoke-Dotnet { & dotnet @args; if($LASTEXITCODE){throw "dotnet $($args[0]) failed"} }
$source=@()
if($Offline){$source=@('--source',"$HOME/.nuget/packages",'-p:NuGetAudit=false')}
if($Mode -ne 'Verify'){
    if(Test-Path $Output){throw 'Use a fresh output directory'}
    New-Item -ItemType Directory -Path $Output|Out-Null
    if($Mode -eq 'Local'){
        Invoke-Dotnet build "$root/Workable.slnx" -c Release "-m:1" "-p:PackageVersion=$Version" @source
    }
    foreach($project in $projects){
        Invoke-Dotnet pack "$root/$project" --configuration Release --no-build --output $Output "-p:PackageVersion=$Version" "-p:PackageReleaseNotesFile=$notes" "-p:BuildInParallel=false"
    }
}
$artifacts=@(Get-ChildItem -LiteralPath $Output -File -Filter '*.nupkg'|Sort-Object Name)
$names=@($expected|ForEach-Object {"$_.$Version.nupkg"})
if(Compare-Object $names @($artifacts.Name) -CaseSensitive){throw 'Package set differs from solution'}
$hashes=[ordered]@{}
foreach($file in $artifacts){
    $hashes[$file.Name]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    $zip=[IO.Compression.ZipFile]::OpenRead($file.FullName)
    try {
        $entry=$zip.Entries |Where-Object FullName -like '*.nuspec'
        $reader=[IO.StreamReader]::new($entry.Open())
        try{$meta=([xml]$reader.ReadToEnd()).package.metadata}finally{$reader.Dispose()}
        if($meta.version -cne $Version -or "$($meta.id).$Version.nupkg" -cne $file.Name -or !$meta.releaseNotes){throw "Invalid metadata $file"}
        foreach($d in $meta.SelectNodes(".//*[local-name()='dependency']")){
            if($d.id -like 'Workable*' -and ($d.id -notin $expected -or $d.version -ne $Version)){throw "Unexpected dependency $($d.id) $($d.version)"}
        }
    }finally{$zip.Dispose()}
}
$manifest=([ordered]@{commit=$Commit;version=$Version;packages=$hashes}|ConvertTo-Json -Compress)
if($Mode -eq 'Verify'){
    if((Get-Content "$Output/manifest.json" -Raw).Trim() -cne $manifest){throw 'Package identity or digest mismatch'}
    Write-Host "Verified $Version from $Commit"
    return
}
$check=Join-Path ([IO.Path]::GetTempPath()) "WorkableCheck-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $check |Out-Null
try {
    $refs=($expected|Where-Object {$_ -ne $tool}|ForEach-Object {'<PackageReference Include="'+$_+'" Version="['+$Version+']" />'}) -join ''
    '<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Library</OutputType></PropertyGroup><ItemGroup>'+$refs+'</ItemGroup></Project>'|Set-Content "$check/Probe.csproj"
    'public sealed class Probe { public Workable.WorkOSContext Context { get; set; } }'|Set-Content "$check/Probe.cs"
    $external=if($Offline){"$HOME/.nuget/packages"}else{'https://api.nuget.org/v3/index.json'}
    @"
    <configuration><packageSources><clear/><add key="feed" value="$Output"/><add key="deps" value="$external"/></packageSources>
    <packageSourceMapping><packageSource key="feed"><package pattern="Workable"/><package pattern="Workable.*"/></packageSource><packageSource key="deps"><package pattern="*"/></packageSource></packageSourceMapping></configuration>
"@|Set-Content "$check/NuGet.Config"
    Invoke-Dotnet restore "$check/Probe.csproj" --configfile "$check/NuGet.Config" --packages "$check/packages" "-p:NuGetAudit=false"
    Invoke-Dotnet build "$check/Probe.csproj" --no-restore -c Release
    $tools=if($Mode -eq 'Local'){"$Output/tools"}else{"$check/tools"}
    $previous=$env:NUGET_PACKAGES
    try {
        $env:NUGET_PACKAGES="$check/packages"
        Invoke-Dotnet tool install $tool --version $Version --tool-path $tools --configfile "$check/NuGet.Config"
    } finally { $env:NUGET_PACKAGES=$previous }
    $installed=& "$tools/workos-dev" --version
    if($LASTEXITCODE -or $installed -cne $Version){throw 'Simulator launch failed'}
} finally {
    $tempRoot=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if((Split-Path $check) -ne $tempRoot -or (Split-Path $check -Leaf) -cnotmatch '^WorkableCheck-[a-f0-9]{32}$'){throw 'Unexpected probe directory'}
    Remove-Item -LiteralPath $check -Recurse -Force
}
$manifest|Set-Content "$Output/manifest.json"
if($Mode -eq 'Local'){
    $pointer=Join-Path (Split-Path $Output) 'current.txt'
    $Version|Set-Content "$pointer.$Version.tmp"
    [IO.File]::Move("$pointer.$Version.tmp",$pointer,$true)
}
Write-Host "Verified $($artifacts.Count) packages in $Output"
