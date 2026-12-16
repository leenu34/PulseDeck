[CmdletBinding()]param([switch]$Alpha)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
$p=Split-Path -Parent $PSScriptRoot; $qa="$p\qa"; $src="$p\updates\src"
$run=Join-Path $qa ('runs\OTA '+[Guid]::NewGuid().ToString('N').Substring(0,8))
foreach($test in @($p,$qa,"$qa\runs",$src)){
 if((Get-Item -LiteralPath $test -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'unexpected link'}
}
if(Test-Path -LiteralPath $run){throw 'run collision'}
New-Item -ItemType Directory -Path "$run\qa","$run\app","$run\updates\src","$run\temp" |Out-Null
$env:DOTNET_CLI_HOME="$run\home"; $env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false'; $env:DOTNET_NOLOGO='1';$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true'
$env:NUGET_PACKAGES=[IO.Path]::Combine($env:USERPROFILE,'.nuget','packages');$env:NUGET_HTTP_CACHE_PATH="$run\home\NugetHTTP"
$env:NUGET_PLUGINS_CACHE_PATH="$run\home\NugetPlugins";$env:NUGET_SCRATCH="$run\home\NugetScratch"
$env:TEMP=$env:TMP="$run\temp";$env:PULSEDECK_OTA_QA_ROOT="$run\temp"
'<configuration><packageSources><clear/></packageSources></configuration>' | Set-Content -LiteralPath "$run\offline.config" -Encoding utf8
$source=Get-ChildItem -LiteralPath $src -File -Recurse|?{$_.Extension -in @('.cs','.csproj') -and $_.FullName -notmatch '\\(?:obj|bin|\.cache)\\'}
$items=@($source)+@(Get-Item -LiteralPath "$qa\OtaTrustChecks.cs","$qa\OtaTrustChecks.csproj","$qa\OtaRestartChecks.cs","$p\app\UpdateRestart.cs")
foreach($file in $items){
 $rel=[IO.Path]::GetRelativePath($p,$file.FullName)
 if(($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $rel.StartsWith('..')){throw 'unexpected file'}
 $to=Join-Path $run $rel
 [void][IO.Directory]::CreateDirectory((Split-Path -Parent $to))
 [IO.File]::Copy($file.FullName,$to,$false)
}
"Snapshot: $run"
Push-Location "$run\qa"; try{
 $opts=@('-p:UseSharedCompilation=false','-p:NuGetAudit=false','--disable-build-servers')
 dotnet restore .\OtaTrustChecks.csproj --configfile "$run\offline.config" @opts|Out-Host; if($LASTEXITCODE){throw 'restore failed'}
 dotnet build .\OtaTrustChecks.csproj -c Release --no-restore @opts|Out-Host; if($LASTEXITCODE){throw 'build failed'}
 $dll="$run\qa\bin\Release\net10.0\UpdateTests.dll"
 if($Alpha){ & dotnet $dll --alpha }else{ & dotnet $dll }
 if($LASTEXITCODE){throw 'offline test failed'}
}finally{Pop-Location}
