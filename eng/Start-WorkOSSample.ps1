#requires -Version 7.2
[CmdletBinding()]
param(
    [switch]$Smoke,
    [string]$PlaywrightRoot="$PSScriptRoot/../apps/web/workable-admin-ui",
    [ValidateRange(1,65535)][int]$SimulatorPort=7320,
    [ValidateRange(1,65535)][int]$ApiPort=7321,
    [ValidateRange(1,65535)][int]$GatewayPort=7322,
    [ValidateRange(1,65535)][int]$WebPort=3320
)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/..").Path
$tool="$root/apps/tools/Workable.WorkOS.Development"
$hostDir="$root/apps/samples/Workable.SampleHost"
$ui="$root/apps/web/workable-admin-ui"
$ports=@($SimulatorPort,$ApiPort,$GatewayPort,$WebPort)
if(($ports | Sort-Object -Unique).Count -ne 4){throw 'Use distinct ports for all four sample services.'}
$sim="https://localhost:$SimulatorPort"
$api="https://localhost:$ApiPort"
$browser="https://localhost:$GatewayPort"
$resource="$api/workable"
$secret=[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$key=[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$roles=@('sample.work-admin','sample.operations.read-all','sample.operations.operate-all','sample.operations.diagnostics','sample.operations.control')
$children=[Collections.Generic.List[Diagnostics.Process]]::new()
$directory=New-TemporaryFile
$database='WorkOSDemo'
if($Smoke){$database='WorkOSSmoke_'+[guid]::NewGuid().ToString('N')}
$server='(localdb)\WorkOSDemo'
function Start-SamplePart($cwd,$exe,$arguments,$settings,$port){
    $info=[Diagnostics.ProcessStartInfo]::new($exe)
    $info.WorkingDirectory=$cwd
    $info.UseShellExecute=$false
    $info.CreateNoWindow=$true
    foreach($k in @($info.Environment.Keys)){
        if($k -match '^(WORKABLE|WORKOS|ASPNETCORE_|Kestrel__|Clients__|PLATFORM_|OpenAI|ApiKey|ClientSecret)'){$info.Environment.Remove($k)|Out-Null}
    }
    $info.Environment['ASPNETCORE_ENVIRONMENT']='Development'
    $info.Environment['DOTNET_ENVIRONMENT']='Development'
    $info.Environment['NEXT_TELEMETRY_DISABLED']='1'
    $info.Environment['Logging__LogLevel__Default']='Warning'
    foreach($k in $settings.Keys){$info.Environment[$k]=$settings[$k]}
    foreach($a in $arguments){$info.ArgumentList.Add($a)}
    $p=[Diagnostics.Process]::Start($info)
    $children.Add($p)
    $end=[DateTime]::UtcNow.AddSeconds(60)
    while(!$p.HasExited -and [DateTime]::UtcNow -lt $end){
        $socket=[Net.Sockets.TcpClient]::new()
        try{if($socket.ConnectAsync('127.0.0.1',$port).Wait(300) -and $socket.Connected){return}}catch{}finally{$socket.Dispose()}
        Start-Sleep -Milliseconds 150
    }
    throw "Sample component on port $port did not start."
}
try{
    if(Get-NetTCPConnection -State Listen|Where-Object LocalPort -in $ports){throw 'Sample ports busy'}
    if((sqllocaldb info) -notcontains 'WorkOSDemo'){sqllocaldb create WorkOSDemo}
    sqllocaldb start WorkOSDemo
    if($LASTEXITCODE){throw 'LocalDB unavailable'}
    @{Users=@{alex=@{Name='Alex';Role='operator'};guest=@{Name='Guest';Role='guest'};viewer=@{Name='Viewer';Role='viewer'}};Roles=@{operator=$roles;guest=@();viewer=@("sample.operations.read-all")}}|ConvertTo-Json -Depth 5|Set-Content $directory.FullName
    $client=@{Mode='Simulator';Port="$SimulatorPort";Directory=$directory.FullName;Organization='demo';ApiKey=$key
        Clients__admin__Secret=$secret;Clients__admin__Resource=$resource;Clients__admin__Redirect="$browser/auth/callback"}
    for($i=0;$i -lt $roles.Length;$i++){$client["Clients__admin__Scopes__$i"]=$roles[$i]}
    $binary=@('bin/Release/net10.0/Workable.WorkOS.Development.dll')
    Start-SamplePart $tool dotnet $binary $client $SimulatorPort
    Start-SamplePart $hostDir dotnet @('bin/Release/net10.0/Workable.SampleHost.dll') @{
        ASPNETCORE_URLS=$api;WorkOS__ClientId='admin';WorkOS__ClientSecret=$secret;WorkOS__Organization='demo'
        WorkOS__Authority=$sim;WorkOS__ApiKey=$key;WorkOS__Audiences__0__Resource=$resource;WorkOS__Audiences__0__Clients__0='admin'
        WORKABLE_SAMPLE_SQLSERVER_CONNECTION_STRING="Server=$server;Initial Catalog=$database;Integrated Security=true;TrustServerCertificate=true"} $ApiPort
    Start-SamplePart $ui node @('node_modules/next/dist/bin/next','dev','-H','127.0.0.1','-p',"$WebPort") @{
        WORKABLE_ADMIN_UI_ALLOW_ANONYMOUS='true';WORKABLE_API_URL="$browser/workable";WORKABLE_ALLOWED_API_URLS="$browser/workable"} $WebPort
    Start-SamplePart $tool dotnet $binary @{
        Mode='Studio';Admin='true';Authority=$sim;Port="$GatewayPort";Api=$api;Web="http://127.0.0.1:$WebPort"
        ClientId='admin';ClientSecret=$secret;Scopes=($roles -join ' ');Resource=$resource} $GatewayPort
    Write-Host "Admin UI $browser  Simulator $sim/dev"
    if($Smoke){
        node --use-system-ca "$PSScriptRoot/Verify-WorkOSSample.cjs" (Resolve-Path $PlaywrightRoot).Path $browser $api
        if($LASTEXITCODE){throw 'Sample smoke failed'}
    }else{while($true){Start-Sleep -Seconds 2}}
}finally{
    foreach($p in $children){if(!$p.HasExited){$p.Kill($true);$p.WaitForExit()};$p.Dispose()}
    Remove-Item -LiteralPath $directory.FullName
    if($Smoke -and $database -cmatch '^WorkOSSmoke_[0-9a-f]{32}$'){
        sqlcmd -S $server -E -d master -b -Q "IF DB_ID('$database') IS NOT NULL BEGIN ALTER DATABASE [$database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$database]; END"
    }
}
