#requires -Version 7.2
<#
.SYNOPSIS
  Build and smoke-test PulseDeck offline for Windows x64.
.EXAMPLE
  .\tools\Pack.ps1 -InputZip '.\PulseDeck-0.1.0-alpha.7-win-x64.zip' -VerifyOnly
.EXAMPLE
  .\tools\Pack.ps1 -InputZip '.\PulseDeck-0.1.0-alpha.7-win-x64.zip'
.EXAMPLE
  .\tools\Pack.ps1 -InputZip '.\PulseDeck-0.1.0-alpha.8-win-x64.zip' -WithOtaSource
.NOTES
  Use a clean, trusted checkout. Requires PowerShell 7.2+, .NET 10 SDK,
  installed 10.0.7 runtime packs, Buttplug 5.0.1 and its dependencies cached.
  Supply a trusted PulseDeck release ZIP for its pinned tosu files and notices.
  The initial maintainer build can use the original LazerLink osu! 1.0.2 ZIP.
  The launcher is always built from source, never copied from the ZIP.
  -WithOtaSource deliberately includes reviewed updater source and adds the
  "updates" offline preview. The reviewed hosted release needs a separate
  -EnableReleaseOta switch, alongside a verified embedded seal; default off.
  -WithEmbeddedSource adds the reviewed embedded-engine bridge source; without
  a seal the app remains external-only. A reviewed seal is optional and only
  accepted on Windows GitHub-hosted CI. Neither the hardware probe nor the OTA fixture is enabled.
  No package feeds, downloads, game launch, device I/O, signing or publishing.
  Build outputs and screenshots are written under release/ inside the checkout.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InputZip,
    [ValidatePattern('^[a-zA-Z0-9_-]{1,48}$')][string]$Tag = ('pack-' + [Guid]::NewGuid().ToString('N')),
    [switch]$VerifyOnly,
    [switch]$WithOtaSource,
    [switch]$EnableReleaseOta,
    [switch]$WithEmbeddedSource,
    [string]$EmbeddedSealDirectory = '',
    [string]$EmbeddedSealManifestSha256 = ''
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Windows x64 required.' }
$repo = Split-Path -Parent $PSScriptRoot
$work = Join-Path "$repo\release" $Tag
$dest = "$work\PulseDeck"
$src = "$work\src"
$archivePath = (Resolve-Path -LiteralPath $InputZip).ProviderPath
foreach ($p in @($archivePath, $repo)) {
    if ($p -notmatch '^[A-Za-z]:\\' -or ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($p))).DriveType -eq 'Network') {
        throw 'Use an archive and checkout on a local disk.'
    }
}
foreach ($p in @($PSScriptRoot, $repo, "$repo\release", $archivePath, "$repo\app")) {
    if ((Test-Path -LiteralPath $p) -and ((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected a normal file or directory: $p"
    }
}
if (!$VerifyOnly -and (Test-Path -LiteralPath $work)) { throw "Output already exists: $Tag" }
$enginePayload = @()
$embeddedSeal = $null
if ($WithEmbeddedSource -or $EmbeddedSealDirectory -or $EmbeddedSealManifestSha256) {
    . "$PSScriptRoot\IntifaceSeal.ps1"
    Assert-IntifaceHostedCI
    if ([bool]$EmbeddedSealDirectory -ne [bool]$EmbeddedSealManifestSha256) {
        throw 'Supply both embedded seal path and reviewed manifest SHA-256.'
    }
    if ($EmbeddedSealDirectory) {
        if (!$VerifyOnly -and !$WithEmbeddedSource) { throw 'Embedded payload requires embedded bridge sources.' }
        $embeddedSeal = Read-IntifaceSeal $EmbeddedSealDirectory $EmbeddedSealManifestSha256
        $enginePayload = @($embeddedSeal.Files)
    }
}
if ($EnableReleaseOta -and ($VerifyOnly -or !$WithOtaSource -or !$WithEmbeddedSource -or !$embeddedSeal)) {
    throw 'Enabling release OTA requires a normal hosted build with reviewed OTA sources and the verified Engine seal.'
}
$lock = @(Import-Csv -Encoding utf8 -LiteralPath "$PSScriptRoot\modules.lock.csv")
if ($lock.Count -ne 10) { throw 'Review the complete tosu and license lock.' }
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    $fromLegacy = $null -ne $zip.GetEntry('LazerLink/tosu/tosu.exe')
    foreach ($r in $lock) {
        if ($r.File -notmatch '^(games\\osu\\tosu\\tosu\.(exe|env)|Info\\[\w.-]+\.(txt|zip))$' -or
            $r.File -match '\.\.' -or !$seen.Add($r.File) -or $r.SHA256 -notmatch '^[A-F0-9]{64}$' -or
            [long]$r.Bytes -lt 1 -or [long]$r.Bytes -gt 125MB) { throw "Invalid lock entry: $($r.File)" }
        $relative = $r.File.Replace('\','/')
        $entryName = if ($fromLegacy) { 'LazerLink/' + ($relative -replace '^games/osu/', '') } else { 'PulseDeck/' + $relative }
        $entry = $zip.GetEntry($entryName)
        if (!$entry -or $entry.Length -ne [long]$r.Bytes) { throw "Missing or wrong length: $entryName" }
        $stream = $entry.Open()
        try {
            if ((Get-FileHash -InputStream $stream).Hash -ne $r.SHA256) { throw "Pinned input mismatch: $entryName" }
        } finally { $stream.Dispose() }
        if (!$VerifyOnly) {
            $to = [IO.Path]::GetFullPath([IO.Path]::Combine($dest, $r.File))
            if (!$to.StartsWith("$dest\", [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid destination.' }
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$to,$false)
            if ((Get-FileHash -LiteralPath $to).Hash -ne $r.SHA256) { throw 'Changed during extraction.' }
        }
    }
    if ($VerifyOnly -and $enginePayload.Count) {
        $namespaceEntries = @($zip.Entries | Where-Object {
            $_.FullName -match '^(?i:PulseDeck[\\/](?:engine[\\/]intiface|Info[\\/]intiface)(?:[\\/]|$))'
        } | ForEach-Object FullName)
        if (Compare-Object @($enginePayload | ForEach-Object { 'PulseDeck/' + $_.Path }) $namespaceEntries -CaseSensitive) {
            throw 'Unexpected embedded engine archive layout.'
        }
        foreach ($item in $enginePayload) {
            $entry = $zip.GetEntry('PulseDeck/' + $item.Path)
            if (!$entry -or $entry.Length -ne $item.Bytes) { throw 'Embedded engine entry missing or changed.' }
            $verify = $entry.Open()
            try { if ((Get-FileHash -InputStream $verify).Hash -cne $item.Sha256) { throw 'Embedded engine archive hash mismatch.' } }
            finally { $verify.Dispose() }
        }
        "Verified $($enginePayload.Count) sealed embedded engine files in the input ZIP."
    }
    "Verified $($lock.Count) pinned tosu and notice files."
} finally { $zip.Dispose() }
if ($VerifyOnly) { return }

# Deliberate source allow-list; local settings and existing binaries stay out.
$files = @(
    'app\App.xaml','app\App.xaml.cs','app\MainWindow.xaml','app\MainWindow.xaml.cs',
    'app\MainWindow.Devices.cs','app\DevicePanelController.cs',
    'app\PulseDeck.csproj',
    'app\CsProfile\CsGsi.cs',
    'app\CsProfile\CsPane.Ui.cs',
    'app\CsProfile\CsPane.xaml',
    'app\CsProfile\CsPane.xaml.cs',
    'app\CsProfile\CsSetup.cs',
    'app\OsuProfile\OsuJudgements.cs',
    'app\OsuProfile\OsuPane.Ui.cs',
    'app\OsuProfile\OsuPane.xaml',
    'app\OsuProfile\OsuPane.xaml.cs',
    'app\OsuProfile\OsuPlayback.cs',
    'app\OsuProfile\OsuPolling.cs',
    'app\OsuProfile\OsuTosuRuntime.cs',
    'app\Session\LegacyGuard.cs',
    'app\Session\ProfileRegistry.cs',
    'app\Session\ProfileSessionHost.cs'
)
if ($WithOtaSource) {
    $files += @(
        'app\UpdateLauncherBridge.cs',
        'app\UpdateReady.cs',
        'app\UpdateStartupCache.cs',
        'app\UpdateRestart.cs',
        'updates\waiter\Grant.cs',
        'updates\waiter\OriginalHandle.cs',
        'updates\waiter\WaiterHost.cs',
        'updates\waiter\SignedCandidateBoundary.cs',
        'updates\waiter\RestartAfterExitAdapter.cs',
        'updates\src\AcceptedUpdateFloor.cs',
        'updates\src\Manifest.cs',
        'updates\src\PortableArchive.cs',
        'updates\src\PortablePaths.cs',
        'updates\src\PortableUpdateCoordinator.cs',
        'updates\src\PortableUpdateTrust.cs',
        'updates\src\PulseDeck.Updates.csproj',
        'updates\src\ReleaseFeed.cs',
        'updates\src\UpdateVersion.cs'
    )
}
if ($WithEmbeddedSource) {
    $files += @(
        'app\Session\DeviceBackend.cs',
        'engine\embedded\src\AuthenticatedWindowsHost.cs',
        'engine\embedded\src\EngineCoordinator.cs',
        'engine\embedded\src\WindowsEngineHost.cs',
        'engine\embedded\src\PulseDeck.EmbeddedEngine.csproj',
        'engine\embedded\client-auth\src\AuthenticatedEngineConnector.cs',
        'engine\embedded\client-auth\src\AuthorizationHandler.cs',
        'engine\embedded\client-auth\src\EngineSecret.cs',
        'engine\embedded\client-auth\src\PulseDeck.EmbeddedClient.csproj'
    )
}
$viewsToCheck = @('osu','cs2','help','osu-pane','cs2-pane','switch','devices')
if ($WithOtaSource) { $viewsToCheck += 'updates' }
$listing = foreach ($file in $files) {
    $parent = Get-Item -LiteralPath (Split-Path -Parent "$repo\$file") -Force
    for ($cursor=$parent; $null -ne $cursor; $cursor=$cursor.Parent) {
        if ($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Invalid source path: $file" }
    }
    $source = Get-Item -LiteralPath "$repo\$file" -Force
    if ($source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Invalid source: $file" }
    if (Select-String -Quiet -LiteralPath $source.FullName -Pattern '(?i)[a-z]:\\users\\|[a-z]:\\development\\|\b(password|secret|api_key)\s*=\s*"|BEGIN (\w+ )?PRIVATE KEY|github_pat_|ghp_[a-zA-Z0-9]{30,}') {
        throw "Review unexpected private data: $file"
    }
    foreach ($folder in @($src,"$dest\Info\src")) {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName("$folder\$file"))
        [IO.File]::Copy($source.FullName, "$folder\$file")
    }
    [pscustomobject]@{File=$file;SHA256=(Get-FileHash -LiteralPath "$src\$file").Hash}
}
$listing | Export-Csv -Encoding utf8 -LiteralPath "$work\source.csv"
$versionProperty = ([xml](Get-Content -Raw -LiteralPath "$src\app\PulseDeck.csproj")).SelectNodes('/Project/PropertyGroup/Version')
if ($versionProperty.Count -ne 1) { throw 'Expected one project version.' }
$version = $versionProperty[0].InnerText
if ($version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$') { throw 'Invalid version.' }
$releaseName = "PulseDeck-$($version)-win-x64.zip"
$readme = Get-Content -Raw -Encoding utf8 -LiteralPath "$PSScriptRoot\readme.ru.txt"
if (!$readme.StartsWith("PulseDeck   $version   |   Windows x64",[StringComparison]::Ordinal)) {
    throw 'The packaged readme is for another version.'
}
if ($EnableReleaseOta) {
    $oldNote = 'Обновление по сети не включено. Не отключай защиту Windows ради запуска.'
    if ([regex]::Matches($readme,[regex]::Escape($oldNote)).Count -ne 1) {
        throw 'Review the packaged OTA instructions before enabling release OTA.'
    }
    $newNote = @(
        'Здесь обновления идут внутри PulseDeck, без браузера: «Обновление» → «Проверить и обновить».',
        'Закрой игру и вернись к списку профилей перед обновлением.',
        'Прошлая папка остаётся для ручного возврата. Не отключай защиту Windows.'
    ) -join [Environment]::NewLine
    $readme = $readme.Replace($oldNote,$newNote)
}
[IO.File]::WriteAllText("$dest\Прочитай.txt",$readme,[Text.UTF8Encoding]::new($true))
foreach ($entry in $enginePayload) {
    $packed = Join-IntifaceRelative $dest $entry.Path
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($packed))
    [IO.File]::Copy($entry.Source,$packed,$false)
    if ((Get-Item -LiteralPath $packed).Length -ne $entry.Bytes -or
        (Get-FileHash -LiteralPath $packed).Hash -cne $entry.Sha256) { throw 'Sealed Intiface bytes changed during staging.' }
}
[void][IO.Directory]::CreateDirectory("$work\temp")
'<configuration><packageSources><clear/></packageSources></configuration>' |
    Set-Content -LiteralPath "$work\offline.config" -Encoding utf8
$dotnet = (Get-Command dotnet.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$vars = @{
    DOTNET_CLI_HOME="$work\home"; DOTNET_CLI_TELEMETRY_OPTOUT='1'; DOTNET_GENERATE_ASPNET_CERTIFICATE='false';
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false'; DOTNET_NOLOGO='1'; DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true';
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1'; DOTNET_BUNDLE_EXTRACT_BASE_DIR="$work\bundle";
    NUGET_PACKAGES=$(if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' });
    NUGET_HTTP_CACHE_PATH="$work\http"; NUGET_PLUGINS_CACHE_PATH="$work\plugins";
    NUGET_SCRATCH="$work\scratch"; TEMP="$work\temp"; TMP="$work\temp"
}
$before = @{}
foreach ($key in $vars.Keys) { $before[$key] = [Environment]::GetEnvironmentVariable($key,'Process') }

function Read-ReleaseOtaStamp([string]$Path) {
    # Inspect compiler output, never load or invoke product code in the packer.
    Add-Type -AssemblyName System.Reflection.Metadata
    $stream = [IO.File]::OpenRead($Path)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream,[Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try {
            $reader = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader(
                $pe,[Reflection.Metadata.MetadataReaderOptions]::Default,$null)
            foreach ($handle in $reader.GetAssemblyDefinition().GetCustomAttributes()) {
                $attribute = $reader.GetCustomAttribute($handle)
                if ($attribute.Constructor.Kind -ne [Reflection.Metadata.HandleKind]::MemberReference) { continue }
                $row = [Reflection.Metadata.Ecma335.MetadataTokens]::GetRowNumber($attribute.Constructor)
                $ctor = $reader.GetMemberReference([Reflection.Metadata.Ecma335.MetadataTokens]::MemberReferenceHandle($row))
                if ($ctor.Parent.Kind -ne [Reflection.Metadata.HandleKind]::TypeReference) { continue }
                $row = [Reflection.Metadata.Ecma335.MetadataTokens]::GetRowNumber($ctor.Parent)
                $type = $reader.GetTypeReference([Reflection.Metadata.Ecma335.MetadataTokens]::TypeReferenceHandle($row))
                if ($reader.GetString($type.Namespace) -cne 'System.Reflection' -or
                    $reader.GetString($type.Name) -cne 'AssemblyMetadataAttribute') { continue }
                # Exact short UTF-8 metadata strings use one-byte lengths. Avoid
                # mutating a boxed BlobReader struct at the PowerShell boundary.
                $blob = $reader.GetBlobBytes($attribute.Value)
                $key = 'PulseDeck.ReleaseOta'
                $valuePosition = 3 + $key.Length
                if ($blob.Length -lt $valuePosition -or $blob[0] -ne 1 -or $blob[1] -ne 0 -or
                    $blob[2] -ne $key.Length -or [Text.Encoding]::UTF8.GetString($blob,3,$key.Length) -cne $key) {
                    continue
                }
                if ($blob.Length -ne ($valuePosition+5) -or $blob[$valuePosition] -ne 2 -or
                    [Text.Encoding]::UTF8.GetString($blob,($valuePosition+1),2) -cne 'v1' -or
                    $blob[$valuePosition+3] -ne 0 -or $blob[$valuePosition+4] -ne 0) {
                    throw 'Malformed or unexpected PulseDeck.ReleaseOta metadata.'
                }
                'v1'
            }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}

function Assert-Files([string]$Folder) {
    $actual = @(Get-ChildItem -LiteralPath $Folder -Recurse -File -Force |
        ForEach-Object { [IO.Path]::GetRelativePath($Folder,$_.FullName) })
    if (Compare-Object @($manifest.File) $actual) { throw 'Unexpected release contents.' }
    foreach ($r in $manifest) {
        $p = Get-Item -LiteralPath "$Folder\$($r.File)"
        if (($p.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $p.Length -ne [long]$r.Bytes -or
            (Get-FileHash -LiteralPath $p.FullName).Hash -ne $r.SHA256) { throw "File mismatch: $($r.File)" }
    }
}
function Test-Launcher([string]$Folder,[string]$Mode) {
    Assert-Files $Folder
    $smoke = "$work\check-$Mode"
    foreach ($child in @('local','roam','temp','bundle')) { [void][IO.Directory]::CreateDirectory("$smoke\$child") }
    $views = foreach ($view in $viewsToCheck) {
        $preview = "$smoke\$view.png"
        $data = [Diagnostics.ProcessStartInfo]::new("$Folder\PulseDeck.exe")
        $data.UseShellExecute = $false
        $data.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        $data.CreateNoWindow = $true
        $data.WorkingDirectory = $smoke
        $data.Environment['TEMP'] = $data.Environment['TMP'] = "$smoke\temp"
        $data.Environment['LOCALAPPDATA'] = "$smoke\local"
        $data.Environment['APPDATA'] = "$smoke\roam"
        $data.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = "$smoke\bundle"
        foreach ($arg in @('--check',$preview,$view)) { $data.ArgumentList.Add($arg) }
        $proc = [Diagnostics.Process]::Start($data)
        try {
            if (!$proc.WaitForExit(45000) -or $proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $preview)) {
                throw "Failed $Mode verification for $view. Do not publish."
            }
        } finally { $proc.Dispose() }
        $bytes = [IO.File]::ReadAllBytes($preview)
        if ([BitConverter]::ToString($bytes,16,8) -ne '00-00-04-38-00-00-02-98') { throw 'Preview is not 1080 x 664.' }
        if ($bytes.Length -lt 1000 -or [Convert]::ToHexString($bytes[0..7]) -ne '89504E470D0A1A0A') { throw 'Invalid PNG' }
        [pscustomobject]@{View=$view;ExitCode=0;Width=($bytes[18]*256+$bytes[19]);Height=($bytes[22]*256+$bytes[23]);
            Preview=$preview;Hash=(Get-FileHash -LiteralPath $preview).Hash}
    }
    if (@($views | Where-Object View -ne 'switch' | Select-Object -ExpandProperty Hash | Sort-Object -Unique).Count -ne ($viewsToCheck.Count - 1)) { throw 'Preview views are not distinct.' }
    if (@(Get-ChildItem "$smoke\local","$smoke\roam" -Force -File -Recurse).Count) { throw 'Unexpected local settings written.' }
    Assert-Files $Folder
    [pscustomobject]@{Mode=$Mode;Sha256=(Get-FileHash -LiteralPath "$Folder\PulseDeck.exe").Hash;Views=$views} |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$work\$Mode.json" -Encoding utf8
    "$Mode - rendered $($views.Count) views"
}
try {
    foreach ($key in $vars.Keys) { [Environment]::SetEnvironmentVariable($key,$vars[$key],'Process') }
    $opts = @('-r','win-x64','-p:SelfContained=true','-p:RuntimeFrameworkVersion=10.0.7',
        '-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:DebugType=none',
        '-p:DebugSymbols=false','-p:NuGetAudit=false','-p:UseSharedCompilation=false','-p:Configuration=Release',
        '-p:Deterministic=true',"-p:PathMap=$src=/_/src",'-p:IncludeSourceRevisionInInformationalVersion=false')
    # Embedded identity comes from the approved seal; official packages exclude both CI-only modes.
    $opts += @('-p:PulseDeckEnableEngineProbe=false', '-p:PulseDeckOtaWpfFixture=false',
        "-p:PulseDeckReleaseOtaEnabled=$($EnableReleaseOta.IsPresent.ToString().ToLowerInvariant())")
    if ($embeddedSeal) {
        $opts += "-p:PulseDeckIntifaceForkSha256=$($embeddedSeal.EngineSha256)"
        $opts += "-p:PulseDeckIntifaceForkLength=$($embeddedSeal.EngineBytes.ToString([Globalization.CultureInfo]::InvariantCulture))"
    } else {
        $opts += @('-p:PulseDeckIntifaceForkSha256=', '-p:PulseDeckIntifaceForkLength=')
    }
    & $dotnet restore "$src\app\PulseDeck.csproj" @opts --configfile "$work\offline.config" --disable-build-servers
    if ($LASTEXITCODE) { throw 'Offline restore failed. Check your .NET SDK and local runtime packs.' }
    & $dotnet publish "$src\app\PulseDeck.csproj" @opts --no-restore --disable-build-servers -c Release -o "$work\published"
    if ($LASTEXITCODE) { throw 'Publish failed.' }
    $published = @(Get-ChildItem "$work\published" -Recurse -File -Force |
        ForEach-Object { [IO.Path]::GetRelativePath("$work\published", $_.FullName) })
    if (Compare-Object @('PulseDeck.exe') $published) { throw 'Review unexpected publish output.' }
    $buildOutput = "$src\app\bin\Release\net10.0-windows\win-x64"
    if ($WithOtaSource) {
        foreach ($dll in @('PulseDeck.dll','PulseDeck.Updates.dll')) {
            $stamps = @(Read-ReleaseOtaStamp (Join-Path $buildOutput $dll))
            if (($EnableReleaseOta -and ($stamps.Count -ne 1 -or $stamps[0] -cne 'v1')) -or
                (!$EnableReleaseOta -and $stamps.Count -ne 0)) { throw "Unexpected compiled OTA mode: $dll" }
        }
    }
    $rc = Get-Content -Raw -LiteralPath (Join-Path $buildOutput 'PulseDeck.runtimeconfig.json') | ConvertFrom-Json
    $fw = @($rc.runtimeOptions.includedFrameworks | ForEach-Object { "$($_.name)/$($_.version)" })
    if (Compare-Object $fw @('Microsoft.NETCore.App/10.0.7','Microsoft.WindowsDesktop.App/10.0.7')) { throw 'Check embedded frameworks.' }
    [IO.File]::Copy("$work\published\PulseDeck.exe","$dest\PulseDeck.exe")
    foreach ($r in $listing) {
        if ((Get-FileHash -LiteralPath "$repo\$($r.File)").Hash -ne $r.SHA256 -or
            (Get-FileHash -LiteralPath "$dest\Info\src\$($r.File)").Hash -ne $r.SHA256) { throw "Source changed during build: $($r.File)" }
    }
    $expected = @($lock.File) + @($files | ForEach-Object { "Info\src\$_" }) + @('PulseDeck.exe','Прочитай.txt')
    $expected += @($enginePayload | ForEach-Object { $_.Path.Replace('/','\') })
    foreach ($entry in $enginePayload) {
        $packed = Join-IntifaceRelative $dest $entry.Path
        if ((Get-Item -LiteralPath $packed).Length -ne $entry.Bytes -or
            (Get-FileHash -LiteralPath $packed).Hash -cne $entry.Sha256) { throw 'Sealed Intiface bytes changed during build.' }
    }
    $manifest = foreach ($name in ($expected | Sort-Object)) {
        $file = Get-Item -LiteralPath "$dest\$name"
        [pscustomobject]@{File=$name;Bytes=$file.Length;SHA256=(Get-FileHash -LiteralPath $file.FullName).Hash}
    }
    $manifest | Export-Csv -LiteralPath "$work\payload.csv" -Encoding utf8
    Test-Launcher $dest candidate
    $artifact = "$work\$releaseName"
    $out = [IO.Compression.ZipFile]::Open($artifact,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($r in $manifest) {
            $entry = 'PulseDeck/' + $r.File.Replace('\','/')
            $zipFile = $out.CreateEntry($entry,[IO.Compression.CompressionLevel]::Optimal)
            $zipFile.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
            $sourceStream = [IO.File]::OpenRead("$dest\$($r.File)")
            try {
                $destination = $zipFile.Open()
                try { $sourceStream.CopyTo($destination) } finally { $destination.Dispose() }
            } finally { $sourceStream.Dispose() }
        }
    } finally { $out.Dispose() }
    $extract = "$work\Проверка ZIP"
    [IO.Compression.ZipFile]::ExtractToDirectory($artifact,$extract)
    Test-Launcher "$extract\PulseDeck" extracted
    foreach ($r in $listing) {
        if ((Get-FileHash -LiteralPath "$repo\$($r.File)").Hash -ne $r.SHA256) { throw "Source changed during checks: $($r.File)" }
    }
    [pscustomobject]@{Tag=$Tag;Archive=$artifact;Count=$manifest.Count;Bytes=(Get-Item -LiteralPath $artifact).Length;
        SHA256=(Get-FileHash -LiteralPath $artifact).Hash;ExeSHA256=(Get-FileHash -LiteralPath "$dest\PulseDeck.exe").Hash;
        PayloadSHA256=(Get-FileHash -LiteralPath "$work\payload.csv").Hash;Timestamp=(Get-Date).ToString('o');
        ReleaseOtaEnabled=$EnableReleaseOta.IsPresent;
        EmbeddedIntifaceManifestSHA256=$(if ($embeddedSeal) { $embeddedSeal.ManifestSha256 });
        EmbeddedIntifaceExeSHA256=$(if ($embeddedSeal) { $embeddedSeal.EngineSha256 })} |
        ConvertTo-Json | Tee-Object -FilePath "$work\package.json"
} finally {
    foreach ($key in $before.Keys) { [Environment]::SetEnvironmentVariable($key,$before[$key],'Process') }
}
