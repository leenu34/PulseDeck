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
 internal enum Action { Configure, Accelerate, Restore }
 
 const string CfgName = "gamestate_integration_lazerlink_cs2.cfg";
 internal const string BackupSuffix = ".pulsedeck-backup";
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
 static string Template(string key,bool fast) {
  return "\"LazerLink CS2\"\r\n{\r\n    \"uri\" \"http://127.0.0.1:37942/gsi\"\r\n    \"timeout\" \"2.0\"\r\n    \"buffer\" \""+(fast?"0.02":"0.1")+"\"\r\n    \"throttle\" \""+(fast?"0.04":"0.1")+"\"\r\n    \"heartbeat\" \"1.0\"\r\n    \"auth\"\r\n    {\r\n        \"token\" \""+key+"\"\r\n    }\r\n    \"data\"\r\n    {\r\n        \"provider\" \"1\"\r\n        \"map\" \"1\"\r\n        \"round\" \"1\"\r\n        \"player_id\" \"1\"\r\n        \"player_state\" \"1\"\r\n        \"player_match_stats\" \"1\"\r\n    }\r\n}\r\n";
 }
 static string Normalize(string s) { return Regex.Replace(s.Trim(),@"[ \t]*\r?\n[ \t]*","\n"); }
 static bool SafeAncestors(string path) {
  for(DirectoryInfo? dir=new(path);dir!=null;dir=dir.Parent)
   if(dir.Exists && Reparse(dir.FullName))return false;
  return true;
 }
 static bool Reparse(string path) { return (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0; }
 static byte[] ReadBounded(string path,int max){
  if(Reparse(path))throw new IOException("Существующий файл является ссылкой.");
  using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
  if(input.Length>max)throw new IOException("Существующий файл слишком большой.");
  var bytes=new byte[(int)input.Length];input.ReadExactly(bytes);
  if(input.ReadByte()!=-1)throw new IOException("Размер существующего файла изменился.");
  return bytes;
 }
 static string SmallText(string path,int max)=>Utf8.GetString(ReadBounded(path,max)).TrimStart('\uFEFF'); static void CreateNew(string path,string content)=>CreateNew(path,Utf8.GetBytes(content));
 static void CreateNew(string path,byte[] content) {
  var stage=Path.Combine(Path.GetDirectoryName(path)!,".lazerlink-gsi-"+Guid.NewGuid().ToString("N")+".tmp");
  bool created=false;
  try {
   using(var stream=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
    created=true;stream.Write(content);stream.Flush(true);
   }
   File.Move(stage,path); created=false; // Never replace an existing file.
  } finally { if(created) try { File.Delete(stage); } catch { } }
 }
 static (string key,bool fast) ReadConfig(string text) {
  var match=CfgKey.Match(text);
  if(match.Success){
   var key=match.Groups[1].Value;
   var normalized=Normalize(text);
   if(normalized==Normalize(Template(key,false)))return (key,false);
   if(normalized==Normalize(Template(key,true)))return (key,true);
  }
  throw new IOException("Существующий конфиг отличается от шаблона PulseDeck. Файлы не изменены.");
 }
 static (string cfg,string token) SafePaths(string root,string local) {
  if(!GameRoot(root)||!Path.IsPathFullyQualified(local)||!LocalDrive(local))throw new IOException("Папка игры или профиль Windows не найдены.");
  var cfg=Path.Combine(CfgDir(root),CfgName);var token=TokenPath(local);
  if(!SafeAncestors(CfgDir(root)) || !SafeAncestors(Path.GetDirectoryName(token)!))
   throw new IOException("Папка назначения является ссылкой. Ничего не изменено.");
  return (cfg,token);
 }
 static string ReadKey(string token) {
  var key=SmallText(token,256).Trim();
  if(!Hex.IsMatch(key))throw new IOException("Существующий gsi.token повреждён. Настройка его не меняет.");
  return key;
 }
 static void SameKey(string left,string right) {
  if(!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left),Encoding.ASCII.GetBytes(right)))
   throw new IOException("Ключ в Steam и ключ PulseDeck различаются. Оба файла оставлены без изменений.");
 }
 static bool Configure(string root,string local) {
  var (cfg,token)=SafePaths(root,local);var tokenDir=Path.GetDirectoryName(token)!;
  var hadToken=File.Exists(token);var hadCfg=File.Exists(cfg);
  string? key=hadToken?ReadKey(token):null;
  if(hadCfg){
   string cfgKey=ReadConfig(SmallText(cfg,16384)).key;
   if(key!=null){SameKey(key,cfgKey);return false;}
   key=cfgKey;
  }
  key??=Key();
  if(!hadToken){
   Directory.CreateDirectory(tokenDir);
   if(!SafeAncestors(tokenDir))throw new IOException("Папка PulseDeck является ссылкой.");
   CreateNew(token,key);
  }
  if(!hadCfg)CreateNew(cfg,Template(key,true));
  return true;
 }

 // Keep the backup under the same Windows account data as the GSI key, away from the Steam library.
 static bool ChangeSpeed(string root,string local,bool restore) {
  var (cfg,token)=SafePaths(root,local);
  if(!File.Exists(cfg)||!File.Exists(token))throw new IOException("Сначала выполни обычную настройку GSI.");
  var key=ReadKey(token);
  var original=ReadBounded(cfg,16384);
  var active=ReadConfig(Utf8.GetString(original).TrimStart('\uFEFF'));
  SameKey(key,active.key);
  if(active.fast==!restore)return false;
  string backup=Path.Combine(Path.GetDirectoryName(token)!,CfgName+BackupSuffix);
  if(!File.Exists(backup)){
   if(restore)throw new IOException("Резервная копия отсутствует. Быстрый конфиг оставлен без изменений.");
   // Save the exact bytes that passed validation, never a later re-read of the original.
   CreateNew(backup,original);
  }
  var saved=ReadBounded(backup,16384);
  var old=ReadConfig(Utf8.GetString(saved).TrimStart('\uFEFF'));
  SameKey(key,old.key);
  if(old.fast)throw new IOException("Резервная копия не содержит базовые параметры. Конфиг не изменён.");
  var stage=Path.Combine(Path.GetDirectoryName(cfg)!,".pulsedeck-gsi-"+Guid.NewGuid().ToString("N")+".tmp");
  bool created=false;
  try {
   var next=restore?saved:Utf8.GetBytes(Template(key,true));
   using(var stream=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
    created=true;stream.Write(next);stream.Flush(true);
   }
   if(!SafeAncestors(Path.GetDirectoryName(cfg)!) || Reparse(cfg)
       || !original.AsSpan().SequenceEqual(ReadBounded(cfg,16384)))
    throw new IOException("Файл GSI изменился параллельно. Настройка отменена.");
   File.Replace(stage,cfg,null);created=false;
  }finally{if(created)try{File.Delete(stage);}catch{}}
  return true;
 } static IEnumerable<string> Values(string text,string field) {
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
 public static (bool ready,bool manual,string message) ConfigureFromPane(string? path,Action action=Action.Configure) {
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
      if(action!=Action.Configure){
    bool restore=action==Action.Restore;
    bool changedSpeed=ChangeSpeed(root,local,restore);
    return (true,false,restore ?
     (changedSpeed?"Базовый GSI восстановлен. Перезапусти CS2.":"Базовый GSI уже настроен.") :
     (changedSpeed?"Быстрый GSI: 20/40 мс. Копия сохранена локально. Перезапусти CS2.":"Быстрый GSI уже настроен."));
   }
   bool changed=Configure(root,local);
   return (true,false,changed ?
    "GSI настроен. Если CS2 уже открыта, перезапусти её один раз." :
    "GSI уже настроен. Чтобы ускорить старую установку, нажми «Ускорить GSI».");
  } catch(UnauthorizedAccessException) { return (false,true,"Windows не разрешила запись в папку Steam или LazerLink."); }
    catch(IOException ex) { return (false,true,ex.Message); }
    catch { return (false,true,"Не удалось проверить путь или настроить GSI. Проверь папку игры."); }
 }
}