param([switch]$Baseline)
[Console]::OutputEncoding=[Text.Encoding]::UTF8; $ErrorActionPreference='Stop'
$p=Split-Path -Parent $PSScriptRoot; $qa="$p\qa"
$set=if($Baseline){'baseline'}else{'candidate'}
$run=Join-Path $qa ("runs\Latency $set "+[Guid]::NewGuid().ToString('N').Substring(0,8))
$src=if($Baseline){"$p\release\v05\Проверка ZIP\PulseDeck\Info\src\app"}else{"$p\app"}
foreach($test in @($p,$qa,"$qa\runs",$src)){if((Get-Item -LiteralPath $test -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'unexpected link'}}
if(Test-Path -LiteralPath $run){throw 'run collision'}
New-Item -ItemType Directory -Path "$run\qa","$run\app","$run\temp" |Out-Null
$env:DOTNET_CLI_HOME="$run\home"; $env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'; $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false'; $env:DOTNET_NOLOGO='1';$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true';$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1';$env:NUGET_PACKAGES=[IO.Path]::Combine($env:USERPROFILE,'.nuget','packages');$env:NUGET_HTTP_CACHE_PATH="$run\home\NugetHTTP";$env:NUGET_PLUGINS_CACHE_PATH="$run\home\NugetPlugins";$env:NUGET_SCRATCH="$run\home\NugetScratch";$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR="$run\bundle";$env:TEMP=$env:TMP="$run\temp"; $env:PULSEDECK_QA_SCRATCH="$run\temp"
'<configuration><packageSources><clear/></packageSources></configuration>' | Set-Content -LiteralPath "$run\offline.config" -Encoding utf8
$source=Get-ChildItem -LiteralPath $src -File -Recurse|?{$_.Extension -in @('.cs','.xaml','.csproj') -and $_.FullName -notmatch '\\(?:obj|bin|\.qa)\\'}
$items=@($source)+@(Get-Item -LiteralPath "$qa\LatencyChecks.cs","$qa\CsNextMatchChecks.cs","$qa\LatencyChecks.csproj")
foreach($file in $items){$root=if($file.DirectoryName -eq $qa){$qa}else{$src};$kind=if($root -eq $qa){'qa'}else{'app'};$rel=[IO.Path]::GetRelativePath($root,$file.FullName);if(($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $rel.StartsWith('..')){throw 'unexpected file'};$to=Join-Path "$run\$kind" $rel; [void][IO.Directory]::CreateDirectory((Split-Path -Parent $to));[IO.File]::Copy($file.FullName,$to,$false)}
"Snapshot: $run"
Push-Location "$run\qa";try{
$opts=@('-p:UseSharedCompilation=false','-p:NuGetAudit=false','--disable-build-servers')
dotnet restore .\LatencyChecks.csproj --configfile "$run\offline.config" @opts|Out-Host; if($LASTEXITCODE){throw 'restore failed'}
dotnet build .\LatencyChecks.csproj -c Release --no-restore @opts|Out-Host; if($LASTEXITCODE){throw 'build failed'}
$bin="$run\qa\bin\Release\net10.0-windows"
$runtimeArgs=if($Baseline){@('85','100','100','--base')}else{@('32','40','20','--historical')}
$proc=Start-Process -FilePath "$bin\LatencyChecks.exe" -WorkingDirectory $bin -WindowStyle Hidden -PassThru -ArgumentList $runtimeArgs -RedirectStandardOutput "$run\result.log" -RedirectStandardError "$run\errors.log"
if(!$proc.WaitForExit(60000)){throw 'synthetic harness timeout'}
Get-Content -LiteralPath "$run\result.log","$run\errors.log" -Encoding UTF8
if($proc.ExitCode -ne 0){throw "synthetic exit $($proc.ExitCode)"}
}finally{Pop-Location}
