#requires -Version 7.4
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    ![IO.Path]::IsPathFullyQualified($env:RUNNER_TEMP)) {
    throw 'The OTA release gate test runs only on GitHub-hosted Windows.'
}

$root = Join-Path $env:RUNNER_TEMP ('PulseDeck-ota-gate-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $root) { throw 'Unexpected fixture collision.' }
[void][IO.Directory]::CreateDirectory($root)
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$app = Join-Path $repo 'app/PulseDeck.csproj'
$updates = Join-Path $repo 'updates/src/PulseDeck.Updates.csproj'
$dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
$nuget = 'https://api.nuget.org/v3/index.json'
$variables = @('PulseDeckReleaseOtaEnabled','PulseDeckOtaWpfFixture','PulseDeckEnableEngineProbe','PulseDeckOtaFixtureSpki')
$original = @{}
foreach ($key in $variables) {
    $original[$key] = [Environment]::GetEnvironmentVariable($key,'Process')
    [Environment]::SetEnvironmentVariable($key,$null,'Process')
}

function Need([bool]$Condition,[string]$Message) {
    if (!$Condition) { throw $Message }
}

function Reject-Build([string]$Project,[string]$Target,[string]$Flag,[string]$Expected) {
    $log = & $dotnet msbuild $Project -nologo ("-t:" + $Target) -p:Configuration=Release -p:PulseDeckReleaseOtaEnabled=true $Flag 2>&1
    $status = $LASTEXITCODE
    Need ($status -ne 0 -and ($log | Out-String).Contains($Expected,[StringComparison]::Ordinal)) "Project did not reject incompatible flag: $Flag"
    Write-Output "PASS build gate rejected $Flag"
}

function Assert-Metadata([bool]$Enabled,[string]$AppDll,[string]$UpdatesDll) {
    $expected = if ($Enabled) { 'true' } else { 'false' }
    & $dotnet $probeDll $expected $AppDll $UpdatesDll
    if ($LASTEXITCODE -ne 0) { throw 'Compiled assembly metadata verification failed.' }
}

function Run-PlainBuild([string]$Name) {
    $out = Join-Path $root ($Name + '-out')
    $artifacts = Join-Path $root ($Name + '-artifacts')
    & $dotnet build $app -c Release --source $nuget --disable-build-servers --artifacts-path $artifacts -o $out -p:ContinuousIntegrationBuild=true
    if ($LASTEXITCODE -ne 0) { throw "$Name plain App build failed." }
    Assert-Metadata $false (Join-Path $out 'PulseDeck.dll') (Join-Path $out 'PulseDeck.Updates.dll')
}

function Find-Compiled([string]$Artifacts,[string]$ProjectName) {
    $matches = @(Get-ChildItem -LiteralPath (Join-Path $Artifacts "bin/$ProjectName") -Recurse -File -Filter "$ProjectName.dll")
    Need ($matches.Count -eq 1) "Expected exactly one compiled metadata input: $ProjectName"
    return $matches[0].FullName
}

function Invoke-Installed([string[]]$Arguments,[int]$Exit,[string]$Name) {
    $start = [Diagnostics.ProcessStartInfo]::new($releaseExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $publish
    $start.RedirectStandardInput = $true
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -match '^(DOTNET_|CORECLR_|COR_|COMPLUS_)') { [void]$start.Environment.Remove($key) }
    }
    $start.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = $extract
    $start.Environment['LOCALAPPDATA'] = $localData
    $start.Environment['APPDATA'] = $roamData
    # Deliberately hostile ambient opt-ins still cannot make compiled-out fixture routes exist.
    foreach ($key in $variables) { $start.Environment[$key] = 'true' }
    $process = [Diagnostics.Process]::Start($start)
    Need ($null -ne $process) "Could not start exact release EXE: $Name"
    try {
        $process.StandardInput.Close() # no signed grant, parent channel, or approval sent
        Need ($process.WaitForExit(16000)) "Unexpected long-lived CLI/GUI: $Name"
        Need ($process.ExitCode -eq $Exit) "Unexpected exit in $Name (got $($process.ExitCode), expected $Exit)"
    }
    finally {
        if (!$process.HasExited) { $process.Kill(); [void]$process.WaitForExit(2000) }
        $process.Dispose()
    }
}

try {
    $probe = Join-Path $root 'metadata-probe'
    [void][IO.Directory]::CreateDirectory($probe)
    [IO.File]::WriteAllText((Join-Path $probe 'GateProbe.csproj'),'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>')
    @'
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

if (!OperatingSystem.IsWindows() ||
    Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" || args.Length != 3) return 2;

bool enabled = args[0] switch { "true" => true, "false" => false, _ => throw new ArgumentException("Expected gate state") };
Inspect(args[1], "PulseDeck", enabled);
Inspect(args[2], "PulseDeck.Updates", enabled);
Console.WriteLine("PASS actual App and updates assembly metadata: ReleaseOta=" + enabled);
return 0;

static void Inspect(string path, string name, bool enabled)
{
    using var input = File.OpenRead(path);
    using var pe = new PEReader(input);
    var reader = pe.GetMetadataReader();
    var assembly = reader.GetAssemblyDefinition();
    Need(reader.GetString(assembly.Name) == name, "Wrong assembly identity");
    var values = new List<string>();
    foreach (var ah in assembly.GetCustomAttributes())
    {
        var attr = reader.GetCustomAttribute(ah);
        if (attr.Constructor.Kind != HandleKind.MemberReference) continue;
        var parent = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent;
        if (parent.Kind != HandleKind.TypeReference) continue;
        var type = reader.GetTypeReference((TypeReferenceHandle)parent);
        if (reader.GetString(type.Namespace) != "System.Reflection" ||
            reader.GetString(type.Name) != "AssemblyMetadataAttribute") continue;
        var blob = reader.GetBlobReader(attr.Value);
        Need(blob.ReadUInt16() == 1, "Invalid AssemblyMetadata prologue");
        var key = blob.ReadSerializedString();
        var value = blob.ReadSerializedString();
        Need(blob.ReadUInt16() == 0 && blob.RemainingBytes == 0, "Invalid AssemblyMetadata payload");
        if (key == "PulseDeck.ReleaseOta") values.Add(value ?? "");
        Need(key != "PulseDeck.OtaFixtureSpki", "There is a hosted fixture key in a non-fixture assembly");
    }
    Need(enabled ? values.SequenceEqual(new[]{"v1"}) : values.Count == 0,
        "Release metadata not exactly as expected in " + name);

    bool inspectedTrust = false;
    foreach (var th in reader.TypeDefinitions)
    {
        var type = reader.GetTypeDefinition(th);
        string typeName = reader.GetString(type.Name);
        Need(typeName != "UpdateOtaFixture", "Hosted fixture type leaked");
        foreach (var mh in type.GetMethods())
            Need(reader.GetString(reader.GetMethodDefinition(mh).Name) is not
                ("CreateHostedFixture" or "RunHeadlessProbeAsync" or "TryCiProbeDestination" or "RunHostedOldAsync"
                 or "RunHostedRecoveryAsync" or "RunHostedShortcutAsync"), "Hosted fixture method leaked");
        if (typeName != "PortableUpdateTrust" || reader.GetString(type.Namespace) != "PulseDeck.Updates") continue;
        Need(name == "PulseDeck.Updates", "Unexpected embedded trust class");
        var constants = new Dictionary<string,string>();
        foreach (var fh in type.GetFields())
        {
            var field = reader.GetFieldDefinition(fh);
            var handle = field.GetDefaultValue();
            if (handle.IsNil) continue;
            var constant = reader.GetConstant(handle);
            if (constant.TypeCode == ConstantTypeCode.String)
                constants.Add(reader.GetString(field.Name),Encoding.Unicode.GetString(reader.GetBlobBytes(constant.Value)));
        }
        Need(constants.GetValueOrDefault("Repository") == "leenu34/PulseDeck", "Changed production repository pin");
        Need(constants.GetValueOrDefault("PublicSpkiBase64") ==
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEqbvbk1rgirAHd2wZcd+90gI94aEVl5kBkg6tbK3YRDZqnFFjI8mXQpHCRsh1jiiBk5GFv7+h/k1H+8Atelgiew==",
            "Changed checked production signing pin");
        inspectedTrust = true;
    }
    Need(inspectedTrust == (name == "PulseDeck.Updates"), "Missing or unexpected trust metadata");
}
static void Need(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}
'@ | Set-Content -LiteralPath (Join-Path $probe 'Program.cs') -Encoding utf8NoBOM
    $probeOutput = Join-Path $probe 'out'
    & $dotnet build (Join-Path $probe 'GateProbe.csproj') -c Release --source $nuget --disable-build-servers -o $probeOutput
    if ($LASTEXITCODE -ne 0) { throw 'Metadata reader did not compile.' }
    $probeDll = Join-Path $probeOutput 'GateProbe.dll'

    Run-PlainBuild 'default'
    foreach ($key in $variables) { [Environment]::SetEnvironmentVariable($key,'true','Process') }
    Run-PlainBuild 'ambient'
    foreach ($key in $variables) { [Environment]::SetEnvironmentVariable($key,$null,'Process') }

    Reject-Build $app 'ValidatePulseDeckReleaseOta' '-p:PulseDeckOtaWpfFixture=true' 'production OTA cannot be combined'
    Reject-Build $app 'ValidatePulseDeckReleaseOta' '-p:PulseDeckEnableEngineProbe=true' 'production OTA cannot be combined'
    Reject-Build $updates 'ValidatePulseDeckOtaTrustModes' '-p:PulseDeckOtaWpfFixture=true' 'release OTA cannot be built with hosted fixture trust'

    $publish = Join-Path $root 'release-image'
    $releaseArtifacts = Join-Path $root 'release-artifacts'
    & $dotnet publish $app -c Release -r win-x64 --self-contained true --source $nuget --disable-build-servers --artifacts-path $releaseArtifacts -o $publish -p:RuntimeFrameworkVersion=10.0.7 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:ContinuousIntegrationBuild=true -p:PulseDeckReleaseOtaEnabled=true
    if ($LASTEXITCODE -ne 0) { throw 'Explicit normal production publish failed.' }
    Assert-Metadata $true (Find-Compiled $releaseArtifacts 'PulseDeck') (Find-Compiled $releaseArtifacts 'PulseDeck.Updates')
    $releaseExe = Join-Path $publish 'PulseDeck.exe'
    Need ((Test-Path -LiteralPath $releaseExe -PathType Leaf) -and
        !(Get-ChildItem -LiteralPath $publish -Filter '*.dll' -File -Recurse)) 'Expected a normal self-contained single-file apphost'

    $extract = Join-Path $root 'dotnet-extract'
    $localData = Join-Path $root 'local-app-data'
    $roamData = Join-Path $root 'roaming-app-data'
    foreach ($dir in @($extract,$localData,$roamData)) { [void][IO.Directory]::CreateDirectory($dir) }
    $json = Join-Path $root 'forbidden-engine-result.json'
    Invoke-Installed -Arguments @('--ci-embedded-intiface-smoke',$json) -Exit 2 -Name 'compiled-out engine probe'
    Need (!(Test-Path -LiteralPath $json)) 'Compiled-out engine probe unexpectedly created a file.'
    foreach ($entrySwitch in @('--ci-ota-update','--ci-ota-render','--ci-ota-shortcut')) {
        Invoke-Installed -Arguments @($entrySwitch) -Exit 2 -Name $entrySwitch
    }
    foreach ($entrySwitch in @('--pulsedeck-waiter-v1','--pulsedeck-candidate-v1','--pulsedeck-forwarded-candidate-v1')) {
        Invoke-Installed -Arguments @($entrySwitch) -Exit 4 -Name $entrySwitch
    }
    Write-Output 'PASS enabled normal executable excludes CI switches and rejects all ungranted private modes'

    foreach ($view in @('updates','devices','switch')) {
        $png = Join-Path $root ("$view.png")
        Invoke-Installed -Arguments @('--check',$png,$view) -Exit 0 -Name $view
        $data = [IO.File]::ReadAllBytes($png)
        Need ($data.Length -gt 1000 -and [Convert]::ToHexString($data[0..7]) -ceq '89504E470D0A1A0A' -and
            [Convert]::ToHexString($data[16..23]) -ceq '0000043800000298') "Invalid inert preview: $view"
    }
    Need (@(Get-ChildItem -LiteralPath $localData,$roamData -File -Force -Recurse).Count -eq 0) 'Preview wrote a file to fixture app data'
    Need (@(Get-ChildItem -LiteralPath $root -Directory -Force | Where-Object Name -like '.pulsedeck-run-*').Count -eq 0) 'Preview tried to prepare an update runtime'
    Write-Output 'PASS exact normal --check updates/devices/switch rendered inert without fixture data or update staging'
}
finally {
    foreach ($key in $variables) { [Environment]::SetEnvironmentVariable($key,$original[$key],'Process') }
}
