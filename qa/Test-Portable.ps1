# Windows / PowerShell 7. Release hash must come from the trusted local build.
[CmdletBinding()]
param(
 [Parameter(Mandatory)][string]$Archive,
 [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSha256,
 [Parameter(Mandatory)][string]$ExtractedRoot,
 [switch]$Integrated,
 [switch]$VerifyNewRulesets,
 [switch]$VerifyLatency,
 [switch]$VerifyPlayback,
 [switch]$VerifyOta,
 [string]$SourceReference,
 [switch]$Smoke
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
function Check([bool]$Pass,[string]$Test) {if(-not $Pass){throw $Test}}
function Digest([string]$file) {(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash}
function Plain([string]$path){
 $item=Get-Item -LiteralPath $path -Force
 Check (-not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) "reparse point $path"
}
$archive=(Resolve-Path -LiteralPath $Archive).Path
$base=(Resolve-Path -LiteralPath $ExtractedRoot).Path.TrimEnd('\')
Plain $archive; Plain $base
Check ((Digest $archive) -eq $ExpectedSha256) 'release ZIP pin mismatch'
$disallowed='(?i)(^|/)(?:\.git|\.vs|\.ssh|\.env|\.nuget|[^/]*\.user|[^/]*\.pdb|[^/]*\.token|[^/]*\.cfg|[^/]*\.key|[^/]*\.pfx|[^/]*\.pem|[^/]*\.log|[^/]*\.lnk|[^/]*\.bat|[^/]*\.cmd|[^/]*\.ps1|[^/]*\.vbs|[^/]*\.url|settings\.json|credentials[^/]*|[.][.])(?:/|$)'
$secrets='(?i)(?:[A-Za-z]:[\\/]+(?:Users|Development)[\\/]+|-----BEGIN [^-\r\n]*PRIVATE KEY-----|github_pat_[A-Za-z0-9_]{20,}|gh[pousr]_[A-Za-z0-9_]{25,}|\b[0-9]{8,12}:[\w-]{30,}|\btoken[\s"=:]+[0-9a-f]{64}\b)'
$pins=@{
 'games/osu/LazerLinkUI.exe'='C1C418F393C19D60A632031D90DD8ED4C624EBEFF4F58B8C62FE187D9B3948C1'
 'games/cs2/LazerLink-CS2.exe'='A9AAF0145A03EFA94FE173343FB4C815C58801F3E2648A93EA17131021679A9E'
 'games/cs2/D3DCompiler_47_cor3.dll'='A05F99734F7C4822FEFC12B367AF21FD0976ED6608752FB1E1E80B6ECE7ECBBB'
 'games/cs2/PenImc_cor3.dll'='D375B118832E672D8175D2C4610DC04CB416D6AB0DA2BC0E1BA620007E4F45E4'
 'games/cs2/PresentationNative_cor3.dll'='0002F81EE5C803CB90329F2AB08556FD6DE29D1DDD6D83446D1D4C19748F25E8'
 'games/cs2/vcruntime140_cor3.dll'='D5E4D9A3E835FA679450145D6A7D94E36573A509317111904D9B3712C30D9066'
 'games/cs2/wpfgfx_cor3.dll'='F4F7A44A3480C0B7B2D5A603CB7D0C41D9AE9B2633A8B30EB59F66A2697045F3'
 'games/cs2-setup/Настроить CS2.exe'='C5BBADBB05AD53D6D85DAF61EAF2A9A9F210FA53AF76186DFC202212B2B96E6F'
 'games/osu/tosu/tosu.exe'='1728C681D59E6FDBF03383D43F0D40C0AB5B35F966376808F525801328D603D1'
 'games/osu/tosu/tosu.env'='52C0BEE8FBF34654C701885CC39CB40E0B1E45DEEDE10793A4968CAD375B82E0'
 'games/osu/Info/tosu-source.zip'='3232DAC84C61988BFC0BF4620875FE863279F78DD696B59B980C448A9208F16E'
 'games/osu/Info/tosu-LGPL.txt'='3B0176BD179DB49BD67FC856AD6BB56566121E328F70D297E97C71241A7FDA58'
 'games/osu/Info/GPL-3.txt'='81CBAE84A29CE7E770BF2BC7B178E50BDA0CE8DE6067ABA661B0BC7B05B562F8'
}
$wanted=@('PulseDeck.exe','profiles/games.json','Info/LICENSE.TXT','Info/THIRD-PARTY-NOTICES.TXT','Info/Desktop-Microsoft.WindowsDesktop.App.versions.txt')+@($pins.Keys)
foreach($id in 'osu','cs2'){
 foreach($f in 'buttplug-license.txt','newtonsoft.json-license.txt','LICENSE.TXT','THIRD-PARTY-NOTICES.TXT'){$wanted+="games/$id/Info/$f"}
}
if($Integrated){
 $pins=@{
  'games/osu/tosu/tosu.exe'=$pins['games/osu/tosu/tosu.exe']
  'games/osu/tosu/tosu.env'=$pins['games/osu/tosu/tosu.env']
  'Info/tosu-source.zip'=$pins['games/osu/Info/tosu-source.zip']
  'Info/tosu-LGPL.txt'=$pins['games/osu/Info/tosu-LGPL.txt']
  'Info/GPL-3.txt'=$pins['games/osu/Info/GPL-3.txt']
  'Info/LICENSE.TXT'='D7A68596AB69B06F51CA278A6545148E4269A9381C26D597C13DF5D88E08CF5B'
  'Info/THIRD-PARTY-NOTICES.TXT'='6D15E10A101C6BFFF2AB4429ED061BF76C456FC4B23AD6B03E0D0F8377148A21'
  'Info/Desktop-Microsoft.WindowsDesktop.App.versions.txt'='9A692B481D9763DC213885F96E3139B5A5EB4E8BD2798F13BA0D66029AD3A735'
  'Info/buttplug-license.txt'='327D899390E3440E594938E26C8F07EE82B8151C42535500256337D023AE3ABD'
  'Info/newtonsoft.json-license.txt'='B98A397897FF55F76CDDC380041507A95A896B2946E0188703BF0496793D6516'
 }
 $wanted=@('PulseDeck.exe','Прочитай.txt')+@($pins.Keys)
 $source=@('App.xaml','App.xaml.cs','MainWindow.xaml','MainWindow.xaml.cs','PulseDeck.csproj',
   'CsProfile/CsGsi.cs','CsProfile/CsPane.Ui.cs','CsProfile/CsPane.xaml','CsProfile/CsPane.xaml.cs','CsProfile/CsSetup.cs',
   'OsuProfile/OsuPane.Ui.cs','OsuProfile/OsuPane.xaml','OsuProfile/OsuPane.xaml.cs',
   'Session/LegacyGuard.cs','Session/ProfileRegistry.cs','Session/ProfileSessionHost.cs')
 if($VerifyNewRulesets -or $VerifyLatency -or $VerifyPlayback -or $VerifyOta){$source+='OsuProfile/OsuJudgements.cs'}
 if($VerifyLatency -or $VerifyPlayback){$source+='OsuProfile/OsuPolling.cs'}
 if($VerifyPlayback -or $VerifyOta){$source+='OsuProfile/OsuPlayback.cs'}
 if($VerifyOta){$source+='UpdateRestart.cs'}
 foreach($item in $source){$wanted+="Info/src/app/$item"}
}
$seen=@{}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$z=[IO.Compression.ZipFile]::OpenRead($archive)
try{
 foreach($entry in $z.Entries){
  $name=$entry.FullName
  Check ($name.StartsWith('PulseDeck/',[StringComparison]::Ordinal)) "wrong root: $name"
  Check ($name -notmatch '[/\\]:|[:\\]|//|(?:^|/)\.{1,2}(?:/|$)|[ .](?:/|$)' -and $name -notmatch $disallowed) "unexpected or unsafe archive entry: $name"
  Check ((($entry.ExternalAttributes -shr 16) -band 0xf000) -ne 0xa000) "symlink in ZIP: $name"
  if(!$entry.Name){continue}
  $rel=$name.Substring(10)
  Check (!$seen.ContainsKey($rel)) "duplicate entry: $rel"
  $full=$base
  foreach($segment in $rel.Split('/')){$full=Join-Path $full $segment; Plain $full}
  Check ((Get-Item -LiteralPath $full).Length -eq $entry.Length) "length mismatch: $rel"
  Check ($entry.Length -gt 0) "empty payload: $rel"
  $stream=$entry.Open()
  try{$hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))}finally{$stream.Dispose()}
  Check ($hash -eq (Digest $full)) "extract mismatch: $rel"
  if($pins.ContainsKey($rel)){Check ($pins[$rel] -eq $hash) "module mismatch: $rel"}
  if($rel -match '\.(exe|dll)$'){Check ($rel -ceq 'PulseDeck.exe' -or $pins.ContainsKey($rel)) "unapproved binary: $rel"}
  if($rel -match '\.(cs|txt|env|json|md|xaml|csproj|xml)$'){
   Check ([IO.File]::ReadAllText($full) -notmatch $secrets) "suspicious sensitive material in $rel (details suppressed)"
  }
  $seen[$rel]=$hash
 }
}finally{$z.Dispose()}
foreach($item in $wanted){Check ($seen.ContainsKey($item)) "missing entry: $item"}
$expanded=@(Get-ChildItem -LiteralPath $base -File -Recurse -Force)
Check ($expanded.Count -eq $seen.Count) 'extra extracted files'
if($Integrated){
 Check ($seen.Count -eq $wanted.Count) 'unexpected integrated payload'
 $repo=if($SourceReference){(Resolve-Path -LiteralPath $SourceReference).Path}else{Split-Path -Parent $PSScriptRoot}
 Plain $repo
 Plain (Join-Path $repo app)
 foreach($item in $source){
  $file=Join-Path $repo "app/$item"
  Plain $file
  $fromZip=[IO.File]::ReadAllText((Join-Path $base "Info/src/app/$item"))
  $fromTree=[IO.File]::ReadAllText($file)
  Check (($fromZip -replace '\r\n',"`n") -ceq ($fromTree -replace '\r\n',"`n")) "source mismatch: $item"
 }
 Check (@($seen.Keys | Where-Object {$_ -match '(?i)LazerLink[^/]*\.exe$|/cs2-setup/'}).Count -eq 0) 'legacy program in integrated ZIP'
}else{
 $catalog=Get-Content -Raw -LiteralPath "$base\profiles\games.json" -Encoding UTF8|ConvertFrom-Json
 Check ($catalog.schemaVersion -eq 1) 'wrong catalog schema'
 foreach($id in 'osu','cs2'){
  $one=@($catalog.games|Where-Object id -eq $id)
  Check ($one.Count -eq 1) "missing/duplicate game $id"
  $module=$one[0].module.Replace('\','/')
  Check ($module.StartsWith("games/$id/") -and $pins.ContainsKey($module) -and $module.EndsWith('.exe') -and $module -notmatch '/tosu/') "bad profile module $id"
  if($id -eq 'cs2'){Check ($one[0].setup.Replace('\','/') -ceq 'games/cs2-setup/Настроить CS2.exe') 'CS2 setup path'}
 }
}
"PASS archive, pins, notices, profile routes, clean paths: $($seen.Count) files"
if(!$Smoke){return}
$dir=Join-Path $PSScriptRoot 'runs'
if(Test-Path -LiteralPath $dir){Plain $dir}
$run=Join-Path $dir ('Smoke '+[Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -Path $run -ItemType Directory -ErrorAction Stop|Out-Null
$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR=Join-Path $run 'bundle'
$env:DOTNET_CLI_HOME=Join-Path $run 'cli'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:TEMP=$env:TMP=$run
$fixture=Join-Path $run 'Только пульт'
New-Item -Path $fixture -ItemType Directory|Out-Null
foreach($file in $expanded){
 $rel=[IO.Path]::GetRelativePath($base,$file.FullName)
 if($rel -match '^games\\'){continue}
 $to=Join-Path $fixture $rel
 [void][IO.Directory]::CreateDirectory((Split-Path -Parent $to))
 [IO.File]::Copy($file.FullName,$to,$false)
}
function Render([string]$gameBase,[string]$name,[string]$tab){
 $exe=Join-Path $gameBase 'PulseDeck.exe'
 Check ((Digest $exe) -eq $seen['PulseDeck.exe']) 'entry changed'
 $png=Join-Path $run ($name+'.png')
 $argsList=@('--check',('"'+$png+'"'))
 if($tab){$argsList+=$tab}
 $proc=Start-Process -FilePath $exe -WorkingDirectory $run -WindowStyle Hidden -ArgumentList $argsList -PassThru
 if(!$proc.WaitForExit(30000)){throw "Timeout $name; no process terminated automatically"}
 Check ($proc.ExitCode -eq 0) "check failed $name : $($proc.ExitCode)"
 $image=[IO.File]::ReadAllBytes($png)
 Check (($image.Length -gt 4096) -and ([Convert]::ToHexString([byte[]]$image[0..7]) -eq '89504E470D0A1A0A')) "invalid PNG $name"
 $w=[Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($image,16))
 $h=[Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($image,20))
 Check ($w -eq 1080 -and $h -eq 664) "unexpected viewport $name"
 "PASS $name exit=0 " + $w+'x'+$h+' '+$png
}
Render $base 'osu' ''
Render $base 'cs2' 'cs2'
Render $base 'help' 'help'
Render $fixture 'missing' ''
Check ((Digest "$run\cs2.png") -ne (Digest "$run\osu.png")) 'identical profile views'
Check ((Digest "$run\help.png") -ne (Digest "$run\osu.png")) 'identical help view'
Check ((Digest "$run\missing.png") -ne (Digest "$run\osu.png")) 'no missing-module indication'
if($Integrated){
 foreach($tab in 'osu-pane','cs2-pane','switch'){Render $base $tab $tab}
 $images=@('osu','cs2','help','osu-pane','cs2-pane','missing') | ForEach-Object { Digest "$run\$_.png" }
 Check (@($images|Sort-Object -Unique).Count -eq 6) 'one or more preview panes missing'
 Check ((Digest "$run\switch.png") -eq (Digest "$run\osu-pane.png")) 'switch failed to return to the initial disarmed osu view'
}
if($VerifyOta){
 Render $base 'updates' 'updates'
 Check ((Digest "$run\updates.png") -ne (Digest "$run\help.png")) 'updates preview was not shown'
}
foreach($entry in $seen.GetEnumerator()){
 Check ((Digest (Join-Path $base $entry.Key)) -eq $entry.Value) "preview modified payload $($entry.Key)"
}
Check (@(Get-ChildItem -LiteralPath $base -File -Recurse -Force).Count -eq $seen.Count) 'preview left unexpected files'
"PASS isolated alpha smoke; no live module, game, device or update test"