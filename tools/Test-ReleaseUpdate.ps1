#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OldZip,
    [Parameter(Mandatory)][string]$OldVersion,
    [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$OldSHA256,
    [Parameter(Mandatory)][string]$NewZip,
    [Parameter(Mandatory)][string]$NewVersion,
    [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$NewSHA256
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Windows x64 offline proof required.' }
$repo = Split-Path -Parent $PSScriptRoot
$release = Join-Path $repo 'release'
foreach ($folder in @($repo, $PSScriptRoot, "$PSScriptRoot\ota-proof", "$repo\updates", "$repo\updates\src", $release)) {
    if ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Unexpected link in proof inputs.'
    }
}
foreach ($z in @($OldZip,$NewZip)) {
    $file = Get-Item -LiteralPath (Resolve-Path -LiteralPath $z).ProviderPath -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        !$file.FullName.StartsWith("$release\",[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Use ordinary reviewed archive files below the checkout release directory.'
    }
    for ($parent = $file.Directory; $null -ne $parent; $parent = $parent.Parent) {
        if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected linked archive parent.' }
    }
}
$old = (Resolve-Path -LiteralPath $OldZip).ProviderPath
$new = (Resolve-Path -LiteralPath $NewZip).ProviderPath
$work = Join-Path $release ('ota-proof-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $work) { throw 'Proof directory collision.' }
foreach ($subdir in @('tools\ota-proof','updates\src','temp')) {
    [void][IO.Directory]::CreateDirectory((Join-Path $work $subdir))
}
$files = @(
    'tools\ota-proof\Program.cs','tools\ota-proof\ReleaseProof.csproj',
    'updates\src\AcceptedUpdateFloor.cs','updates\src\Manifest.cs','updates\src\PortableArchive.cs','updates\src\PortablePaths.cs',
    'updates\src\PortableUpdateCoordinator.cs','updates\src\PortableUpdateTrust.cs',
    'updates\src\PulseDeck.Updates.csproj','updates\src\ReleaseFeed.cs','updates\src\UpdateVersion.cs'
)
$copies = foreach ($name in $files) {
    $input = Get-Item -LiteralPath "$repo\$name" -Force
    if ($input.PSIsContainer -or ($input.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected source: $name"
    }
    [IO.File]::Copy($input.FullName, "$work\$name", $false)
    [pscustomobject]@{File=$name;SHA256=(Get-FileHash -LiteralPath "$work\$name").Hash}
}
$copies | Export-Csv -Encoding utf8 -LiteralPath "$work\source.csv"
'<configuration><packageSources><clear/></packageSources></configuration>' |
    Set-Content -LiteralPath "$work\offline.config" -Encoding utf8
$envVars=@{
    DOTNET_CLI_HOME="$work\home"; DOTNET_CLI_TELEMETRY_OPTOUT='1'; DOTNET_GENERATE_ASPNET_CERTIFICATE='false';
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false'; DOTNET_NOLOGO='1'; DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true';
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1';
    NUGET_PACKAGES=$(if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' });
    NUGET_HTTP_CACHE_PATH="$work\http"; NUGET_PLUGINS_CACHE_PATH="$work\plugins";
    NUGET_SCRATCH="$work\scratch"; TEMP="$work\temp"; TMP="$work\temp"
}
$before=@{}
foreach ($key in $envVars.Keys) { $before[$key]=[Environment]::GetEnvironmentVariable($key,'Process') }
try {
    foreach ($key in $envVars.Keys) { [Environment]::SetEnvironmentVariable($key,$envVars[$key],'Process') }
    $dotnet=(Get-Command dotnet.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $project="$work\tools\ota-proof\ReleaseProof.csproj"
    & $dotnet restore $project --configfile "$work\offline.config" --disable-build-servers -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Offline fixture restore failed.' }
    & $dotnet build $project -c Release --no-restore --disable-build-servers -p:UseSharedCompilation=false
    if ($LASTEXITCODE) { throw 'Offline fixture build failed.' }
    & $dotnet "$work\tools\ota-proof\bin\Release\net10.0\UpdateTests.dll" $work $old $OldVersion $OldSHA256 $new $NewVersion $NewSHA256 |
        Tee-Object -FilePath "$work\result.txt"
    if ($LASTEXITCODE) { throw 'Offline real-archive staging fixture failed.' }
    "Fixture: $work"
} finally {
    foreach ($key in $before.Keys) { [Environment]::SetEnvironmentVariable($key,$before[$key],'Process') }
}
