using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

using Microsoft.Win32;

namespace PulseDeck.CsProfile;
internal static class GsiSetup {
 
 const string CfgName = "gamestate_integration_lazerlink_cs2.cfg";
 static readonly Encoding Utf8 = new UTF8Encoding(false);
 static readonly Regex Hex = new Regex(@"\A[0-9A-Fa-f]{64}\z");
 static readonly Regex CfgKey = new Regex(@"""token""[ \t]+""([0-9A-Fa-f]{64})""");
 static bool LocalDrive(string path) {
  try { var drive=Path.GetPathRoot(path); return drive!=null && drive.Length==3 && drive[1]==':' && new DriveInfo(drive).DriveType is DriveType.Fixed or DriveType.Removable; } catch { return false; }
 }
 static string Executable(string root) { return Path.Combine(root,"game","bin","win64","cs2.exe"); }
 static string CfgDir(string root) { return Path.Combine(root,"game","csgo","cfg"); }
 static string TokenPath(string local) { return Path.Combine(local,"LazerLink-CS2","gsi.token"); }
 static bool GameRoot(string root) { return LocalDrive(root) && File.Exists(Executable(root)) && Directory.Exists(CfgDir(root)); }
 static string Key() {
  var key=new byte[32]; using(var rng=RandomNumberGenerator.Create())rng.GetBytes(key);
  return BitConverter.ToString(key).Replace("-","").ToLowerInvariant();
 }
 static string Template(string key) {
  return "\"LazerLink CS2\"\r\n{\r\n    \"uri\" \"http://127.0.0.1:37942/gsi\"\r\n    \"timeout\" \"2.0\"\r\n    \"buffer\" \"0.1\"\r\n    \"throttle\" \"0.1\"\r\n    \"heartbeat\" \"1.0\"\r\n    \"auth\"\r\n    {\r\n        \"token\" \""+key+"\"\r\n    }\r\n    \"data\"\r\n    {\r\n        \"provider\" \"1\"\r\n        \"map\" \"1\"\r\n        \"round\" \"1\"\r\n        \"player_id\" \"1\"\r\n        \"player_state\" \"1\"\r\n        \"player_match_stats\" \"1\"\r\n    }\r\n}\r\n";
 }
 static string Normalize(string s) { return Regex.Replace(s.Trim(),@"[ \t]*\r?\n[ \t]*","\n"); }
 static bool SafeAncestors(string path) {
  for(DirectoryInfo? dir=new(path);dir!=null;dir=dir.Parent)
   if(dir.Exists && Reparse(dir.FullName))return false;
  return true;
 }
 static bool Reparse(string path) { return (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0; }
 static string SmallText(string path,long max) {
  if(Reparse(path)||new FileInfo(path).Length>max)throw new IOException("Существующий файл слишком большой или является ссылкой.");
  return File.ReadAllText(path);
 }
 static void CreateNew(string path,string content) {
  var stage=Path.Combine(Path.GetDirectoryName(path)!,".lazerlink-gsi-"+Guid.NewGuid().ToString("N")+".tmp");
  bool created=false;
  try {
   using(var stream=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
    created=true; var bytes=Utf8.GetBytes(content); stream.Write(bytes,0,bytes.Length);
   }
   File.Move(stage,path); created=false; // Never replace an existing file.
  } finally { if(created) try { File.Delete(stage); } catch { } }
 }
 static bool Configure(string root,string local) {
  if(!GameRoot(root))throw new IOException("Папка не похожа на установленную CS2.");
  var cfg=Path.Combine(CfgDir(root),CfgName); var token=TokenPath(local); var tokenDir=Path.GetDirectoryName(token)!;
  if(!SafeAncestors(CfgDir(root)) || !SafeAncestors(tokenDir))throw new IOException("Папка назначения является ссылкой. Ничего не изменено.");
  var hadToken=File.Exists(token); var hadCfg=File.Exists(cfg);
  string? key=null, cfgKey=null;
  if(hadToken) {
   key=SmallText(token,256).Trim();
   if(!Hex.IsMatch(key))throw new IOException("Существующий gsi.token повреждён. Настройка его не меняет.");
  }
  if(hadCfg) {
   var text=SmallText(cfg,16384); var match=CfgKey.Match(text);
   if(!match.Success || Normalize(text)!=Normalize(Template(match.Groups[1].Value)))
    throw new IOException("Файл "+CfgName+" уже существует и не совпадает с шаблоном. Он не был изменён.");
   cfgKey=match.Groups[1].Value;
  }
  if(hadToken && hadCfg) {
   if(!String.Equals(key,cfgKey,StringComparison.Ordinal))
    throw new IOException("Ключ в Steam и ключ LazerLink различаются. Оба файла оставлены без изменений.");
   return false;
  }
  if(key==null)key=cfgKey??Key();
  if(!hadToken) {
   Directory.CreateDirectory(tokenDir);
   if(Reparse(tokenDir))throw new IOException("Папка LazerLink является ссылкой.");
   CreateNew(token,key);
  }
  if(!hadCfg)CreateNew(cfg,Template(key));
  return true;
 }
 static IEnumerable<string> Values(string text,string field) {
  var pattern="(?mi)^\\s*\""+Regex.Escape(field)+"\"\\s*\"((?:\\\\.|[^\"\\\\])*)\"";
  foreach(Match m in Regex.Matches(text,pattern))yield return m.Groups[1].Value.Replace(@"\\",@"\").Replace("\\\"","\"");
 }
 static void AddPath(HashSet<string> paths,string? candidate) {
  if(String.IsNullOrWhiteSpace(candidate)) return;
  try { if(Path.IsPathRooted(candidate) && LocalDrive(candidate) && Directory.Exists(candidate))paths.Add(Path.GetFullPath(candidate)); } catch {}
 }
 static IEnumerable<string> SteamRoots() {
  var dirs=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  foreach(var hive in new[]{RegistryHive.CurrentUser,RegistryHive.LocalMachine})
   foreach(var view in new[]{RegistryView.Registry32,RegistryView.Registry64}) try {
    using(var baseKey=RegistryKey.OpenBaseKey(hive,view))
    using(var steam=baseKey.OpenSubKey(@"Software\Valve\Steam",false)) if(steam!=null) {
     AddPath(dirs,steam.GetValue("SteamPath") as string); AddPath(dirs,steam.GetValue("InstallPath") as string);
    }
   } catch {}
  foreach(var e in new[]{"ProgramFiles","ProgramFiles(x86)"}){
   var d=Environment.GetEnvironmentVariable(e); if(!String.IsNullOrEmpty(d))AddPath(dirs,Path.Combine(d,"Steam"));
  }
  return dirs;
 }
 static List<string> Discover(IEnumerable<string> roots) {
  var libraries=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  foreach(var root in roots) {
   AddPath(libraries,root);
   foreach(var sub in new[]{"steamapps","config"}) try {
    var vdf=Path.Combine(root,sub,"libraryfolders.vdf"); if(!File.Exists(vdf))continue;
    var text=SmallText(vdf,1048576);
    foreach(var entry in Values(text,"path"))AddPath(libraries,entry);
    foreach(Match m in Regex.Matches(text,@"(?m)^\s*""[0-9]+""\s*""([A-Za-z]:[^""]+)"""))
     AddPath(libraries,m.Groups[1].Value.Replace(@"\\",@"\"));
   } catch {}
  }
  var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  foreach(var lib in libraries) try {
   var apps=Path.Combine(lib,"steamapps"); var manifest=Path.Combine(apps,"appmanifest_730.acf");
   if(!File.Exists(manifest))continue;
   var text=SmallText(manifest,524288);
   if(!Values(text,"appid").Contains("730"))continue;
   var name=Values(text,"installdir").FirstOrDefault();
   if(String.IsNullOrWhiteSpace(name)||name=="."||name==".."||name.IndexOfAny(Path.GetInvalidFileNameChars())>=0)continue;
   var root=Path.Combine(apps,"common",name);
   if(GameRoot(root))found.Add(Path.GetFullPath(root));
  } catch {}
  return found.ToList();
 }
 static string? FindParent(string? path) {
  for(int i=0;i<5 && !String.IsNullOrEmpty(path);i++) {
   if(GameRoot(path))return path;
   var parent=Directory.GetParent(path); path=parent==null?null:parent.FullName;
  }
  return null;
 }
 public static (bool ready,bool manual,string message) ConfigureFromPane(string? path) {
  try {
   path=path?.Trim().Trim('\"');
   if(!string.IsNullOrWhiteSpace(path) && !Path.IsPathFullyQualified(path))
    return (false,true,"Вставь полный путь к папке игры CS2, затем снова нажми «Настроить GSI».");
   var roots=string.IsNullOrWhiteSpace(path)?Discover(SteamRoots()):[];
   var root=string.IsNullOrWhiteSpace(path)?(roots.Count==1?roots[0]:null):FindParent(path.Trim('"'));
   if(root==null) return (false,true,roots.Count>1?
    "Steam нашёл несколько копий. Вставь полный путь нужной папки игры.":
    "CS2 не найдена. Вставь полный путь к папке Counter-Strike Global Offensive и нажми «Настроить GSI».");
   var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
   if(string.IsNullOrEmpty(local)||!LocalDrive(local)||!Directory.Exists(local))
    return (false,true,"Не найдена папка локальных данных Windows.");
   bool changed=Configure(root,local);
   return (true,false,changed ?
    "GSI настроен. Если CS2 уже открыта, перезапусти её один раз." :
    "GSI уже настроен. Если ключ добавлен при запущенной CS2, перезапусти игру.");
  } catch(UnauthorizedAccessException) { return (false,true,"Windows не разрешила запись в папку Steam или LazerLink."); }
    catch(IOException ex) { return (false,true,ex.Message); }
    catch { return (false,true,"Не удалось проверить путь или настроить GSI. Проверь папку игры."); }
 }
}