[CmdletBinding()]param([string]$ReleaseRoot = '-')
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$base=$PSScriptRoot
$qa=Join-Path $base '.qa'
foreach($dir in @($base,$qa)){
    if((Test-Path -LiteralPath $dir) -and ((Get-Item -Force -LiteralPath $dir).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Invalid QA directory'}
}
$run=Join-Path $qa ([guid]::NewGuid().ToString('N'))
$fixture=Join-Path $run 'Проверка с пробелами'
$outside=Join-Path $run 'other'
foreach($dir in @($run,$fixture,$outside,"$outside\sub","$run\temp","$run\home","$run\check")){[void][IO.Directory]::CreateDirectory($dir)}
[IO.File]::WriteAllText("$outside\file.txt",'fixture')
[IO.File]::WriteAllText("$outside\sub\file.txt",'fixture')
[void](New-Item -ItemType Junction -Path "$fixture\junction" -Target $outside)
foreach($file in @('GameCatalog.cs','CatalogChecks.cs','CatalogChecks.csproj')){
    Copy-Item -LiteralPath (Join-Path $base $file) -Destination "$run\check"
}
'<configuration><packageSources><clear/></packageSources></configuration>' | Set-Content -LiteralPath "$run\offline.config" -Encoding UTF8
$env:DOTNET_CLI_HOME="$run\home"
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false'
$env:DOTNET_NOLOGO='1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1'
$env:NUGET_PACKAGES="$run\home\packages"
$env:NUGET_HTTP_CACHE_PATH="$run\home\cache"
$env:TEMP=$env:TMP="$run\temp"
$dotnet=(Get-Command dotnet.exe).Source
Push-Location -LiteralPath "$run\check"
try{
    & $dotnet restore .\CatalogChecks.csproj --configfile "$run\offline.config" --disable-build-servers
    if($LASTEXITCODE){throw 'Offline restore failed'}
    & $dotnet build .\CatalogChecks.csproj --no-restore --disable-build-servers -c Release
    if($LASTEXITCODE){throw 'Catalog build failed'}
    & $dotnet .\bin\Release\net10.0\CatalogChecks.dll $base $run $ReleaseRoot
    if($LASTEXITCODE){throw 'Catalog checks failed'}
}finally{Pop-Location}

