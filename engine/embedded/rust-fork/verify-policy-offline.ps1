$ErrorActionPreference='Stop'
$root=$PSScriptRoot
$checked=Join-Path $root 'review-source\crates\buttplug_transport_websocket_tungstenite\src\websocket_server.rs'
$out=Join-Path $root 'read-only-policy-test'
[IO.Directory]::CreateDirectory($out)|Out-Null
$env:TEMP=$out
$env:TMP=$out
$rust="$env:USERPROFILE\.rustup\toolchains\stable-x86_64-pc-windows-msvc\bin\rustc.exe"
$cache="$env:USERPROFILE\.cargo\registry\src\index.crates.io-1949cf8c6b5b557f"
$vc='C:\Program Files\Microsoft Visual Studio\18\Community\VC\Tools\MSVC\14.50.35717'
$kit="${env:ProgramFiles(x86)}\Windows Kits\10\Lib\10.0.26100.0"
if(!(Test-Path -LiteralPath (Join-Path $vc 'bin\Hostx64\x64\link.exe'))){throw 'Existing MSVC linker unavailable'}
$env:PATH=(Join-Path $vc 'bin\Hostx64\x64')+';'+$env:PATH
$env:LIB=(Join-Path $vc 'lib\x64')+';'+(Join-Path $kit 'ucrt\x64')+';'+(Join-Path $kit 'um\x64')
function Rs([string[]]$a){ & $rust @a; if($LASTEXITCODE){throw "Existing rustc failed with $LASTEXITCODE"} }
$bytes=Join-Path $out 'libbytes.rlib'
$itoa=Join-Path $out 'libitoa.rlib'
$http=Join-Path $out 'libhttp.rlib'
$subtle=Join-Path $out 'libsubtle.rlib'
$zeroize=Join-Path $out 'libzeroize.rlib'
Rs @('--crate-name','bytes','--crate-type','rlib','--edition','2021','--cfg','feature="std"',(Join-Path $cache 'bytes-1.12.1\src\lib.rs'),'-o',$bytes)
Rs @('--crate-name','itoa','--crate-type','rlib','--edition','2021',(Join-Path $cache 'itoa-1.0.18\src\lib.rs'),'-o',$itoa)
Rs @('--crate-name','http','--crate-type','rlib','--edition','2021','--cfg','feature="std"','--extern',"bytes=$bytes",'--extern',"itoa=$itoa",(Join-Path $cache 'http-1.5.0\src\lib.rs'),'-o',$http)
Rs @('--crate-name','subtle','--crate-type','rlib','--edition','2018',(Join-Path $cache 'subtle-2.6.1\src\lib.rs'),'-o',$subtle)
Rs @('--crate-name','zeroize','--crate-type','rlib','--edition','2024',(Join-Path $cache 'zeroize-1.9.1\src\lib.rs'),'-o',$zeroize)
$s=[IO.File]::ReadAllText($checked)
$start=$s.IndexOf('/// Private, one-process PulseDeck bearer.')
$finish=$s.IndexOf('#[derive(Clone, Debug)]',$start)
$ts=$s.IndexOf('  #[test]'+[char]10+'  fn pulsedeck_preupgrade_policy_without_io()')
$te=$s.IndexOf('  #[tokio::test]',$ts)
if($start -lt 0 -or $finish -le $start -or $ts -lt 0 -or $te -le $ts){throw 'Exact source markers missing'}
$prefix=@(
  'use std::{fmt, sync::Arc};',
  'use subtle::ConstantTimeEq;',
  'use zeroize::Zeroizing;',
  'use http::{StatusCode, header};',
  'type Request = http::Request<()>;',
  'type ErrorResponse = http::Response<Option<String>>;'
) -join [char]10
$f=Join-Path $out 'auth_policy.rs'
[IO.File]::WriteAllText($f,$prefix+[char]10+$s.Substring($start,$finish-$start)+'mod tests { '+$s.Substring($ts,$te-$ts)+'}',[Text.UTF8Encoding]::new($false))
$exe=Join-Path $out 'auth_policy.exe'
Rs @('--edition','2024','--test','-L',"dependency=$out",'--extern',"subtle=$subtle",'--extern',"zeroize=$zeroize",'--extern',"http=$http",$f,'-o',$exe)
& $exe --test-threads 1
if($LASTEXITCODE){throw 'Pure policy tests failed'}
