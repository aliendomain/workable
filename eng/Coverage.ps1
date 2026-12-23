$ErrorActionPreference='Stop'
foreach($pair in @(
    @{Dir="Workable.Tests";Names=@("Core")},
    @{Dir="extensions/sqlserver/Workable.SqlServer.Tests";Names=@("Workable.SqlServer")},
    @{Dir="Workable.WorkOS.Tests";Names=@("Workable.WorkOS","Workable.WorkOS.Development")}
)){
    $file=Get-ChildItem "$PSScriptRoot/../tests/$($pair.Dir)/TestResults/*/coverage.cobertura.xml"|Sort-Object LastWriteTime -Descending|Select-Object -First 1
    if(!$file){throw "Missing coverage for $($pair.Dir)"}
    $report=([xml](Get-Content $file.FullName -Raw)).coverage
    foreach($name in $pair.Names){
        if($name -eq 'Core'){
            $covered=[long]$report.'branches-covered'
            $total=[long]$report.'branches-valid'
        }else{
            $covered=$total=0
            $pkg=$report.packages.package|Where-Object name -eq $name
            foreach($line in $pkg.classes.class.lines.line){
                if($line.'condition-coverage' -match '\((\d+)/(\d+)\)'){
                    $covered+=[int]$Matches[1]
                    $total+=[int]$Matches[2]
                }
            }
            if($name -ne 'Workable.SqlServer' -and [double]$pkg.'branch-rate' -lt 0.95){throw "Raw branch gate failed for $name"}
        }
        Write-Host "$name $covered/$total"
        if(!$total -or 100*$covered -lt 95*$total){throw "$name coverage below 95%"}
    }
}
