using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PulseDeck.OsuProfile;

// tosu v4.27.0's Windows pkg build writes config, logs, static files and cache
// relative to process.execPath, not the current directory. Never run from the signed app tree.
// https://github.com/tosuapp/tosu/blob/v4.27.0/packages/common/utils/directories.ts
internal sealed class OsuTosuRuntime : IDisposable
{
    internal const int ExecutableBytes=107008232;
    const string ExecutableSha="1728C681D59E6FDBF03383D43F0D40C0AB5B35F966376808F525801328D603D1";
    const string SeedSha="52C0BEE8FBF34654C701885CC39CB40E0B1E45DEEDE10793A4968CAD375B82E0";
    const int SeedBytes=162;
    const string RuntimeFolder=".PulseDeck-tosu-runtime";
    readonly string parent,path;
    readonly List<SafeFileHandle> guards;
    readonly Semaphore slot;
    FileStream? executable;
    readonly List<SafeFileHandle> writableGuards=new();
    bool started,disposed;

    OsuTosuRuntime(string parent,string path,List<SafeFileHandle> guards,Semaphore slot)
        =>(this.parent,this.path,this.guards,this.slot)=(parent,path,guards,slot);

    internal static OsuTosuRuntime Prepare(string installedRoot,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string install=Path.TrimEndingDirectorySeparator(Path.GetFullPath(installedRoot));
        string? volume=Path.GetPathRoot(install);
        string? outside=Path.GetDirectoryName(install);
        if(volume==null || outside==null || volume.Length!=3 || volume[1]!=':' ||
            new DriveInfo(volume).DriveType!=DriveType.Fixed)
            throw new IOException("Распакуй PulseDeck в обычную папку на локальном диске.");
        var shared=Path.Combine(outside,RuntimeFolder);
        if(shared.Equals(install,StringComparison.OrdinalIgnoreCase) ||
            shared.StartsWith(install+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Папка состояния tosu пересекается с установкой.");
        // One active bundled tosu process per Windows session. Never borrow or stop another tosu.
        var slot=new Semaphore(1,1,@"Local\PulseDeck.TosuRuntime.v1");
        if(!slot.WaitOne(0)){slot.Dispose();throw new IOException("Встроенный tosu уже занят другим окном PulseDeck.");}

        var sourceGuards=new List<SafeFileHandle>();
        var runtimeGuards=new List<SafeFileHandle>();
        OsuTosuRuntime? runtime=null;
        try{
            string module=Path.Combine(install,"games","osu","tosu");
            GuardChain(module,sourceGuards);
            using var seed=ReadRegular(Path.Combine(module,"tosu.env"));
            using var source=ReadRegular(Path.Combine(module,"tosu.exe"));
            if(seed.Length!=SeedBytes || source.Length!=ExecutableBytes)
                throw new IOException("Файлы tosu не совпадают с комплектом PulseDeck.");
            byte[] config=new byte[SeedBytes];
            seed.ReadExactly(config);
            if(!Convert.ToHexString(SHA256.HashData(config)).Equals(SeedSha,StringComparison.Ordinal))
                throw new IOException("Шаблон настроек tosu не совпадает с комплектом PulseDeck.");

            token.ThrowIfCancellationRequested();
            // The parents stay open without ShareDelete; no symlink/junction traversal or path swap.
            GuardChain(outside,runtimeGuards);
            if(!CreateDirectory(shared,IntPtr.Zero) && Marshal.GetLastWin32Error()!=183)
                throw new IOException("Нужна папка с правом записи рядом с PulseDeck для tosu.");
            runtimeGuards.Add(GuardDirectory(shared));
            string key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(install.ToUpperInvariant()))[..12]);
            string run=Path.Combine(shared,"run-"+key+"-"+Guid.NewGuid().ToString("N"));
            CreatePrivateRun(run);
            // CreateDirectory was exclusive. Don't use, trust or delete any pre-existing run.
            runtime=new OsuTosuRuntime(shared,run,runtimeGuards,slot);
            runtimeGuards.Add(GuardDirectory(run));
            runtime.runGuarded=true;
            foreach(string role in new[]{"temp","logs","static",".cache","settings"}){
                string writable=Path.Combine(run,role);
                if(!CreateDirectory(writable,IntPtr.Zero))throw new IOException("Не удалось создать рабочую папку tosu.");
                runtime.writableGuards.Add(GuardDirectory(writable));
            }
            using(var configFile=new FileStream(Path.Combine(run,"tosu.env"),FileMode.CreateNew,
                FileAccess.Write,FileShare.None))
                configFile.Write(config);
            string exe=Path.Combine(run,"tosu.exe");
            using(var target=new FileStream(exe,FileMode.CreateNew,FileAccess.Write,FileShare.None,128*1024,
                FileOptions.SequentialScan)){
                byte[] buffer=ArrayPool<byte>.Shared.Rent(1024*1024);
                try{
                    int count;
                    long total=0;
                    while((count=source.Read(buffer,0,buffer.Length))!=0){
                        token.ThrowIfCancellationRequested();
                        if((total+=count)>ExecutableBytes)throw new IOException("Некорректный размер tosu.");
                        target.Write(buffer,0,count);
                    }
                    if(total!=ExecutableBytes)throw new IOException("Неполная копия tosu.");
                }finally{ArrayPool<byte>.Shared.Return(buffer);}
            }
            // Re-open with no follow, check bytes on the exact file and hold a no-write/no-delete
            // share through Process.Start. Closing the creator cannot substitute a different EXE.
            runtime.executable=ReadRegular(exe);
            if(runtime.executable.Length!=ExecutableBytes ||
                !Convert.ToHexString(SHA256.HashData(runtime.executable)).Equals(ExecutableSha,StringComparison.Ordinal))
                throw new IOException("Исполняемый файл tosu не совпадает с комплектом PulseDeck.");
            token.ThrowIfCancellationRequested();
            return runtime;
        }catch{
            if(runtime!=null)runtime.Dispose();
            else{
                DisposeGuards(runtimeGuards);
                slot.Release();slot.Dispose();
            }
            throw;
        }finally{DisposeGuards(sourceGuards);}
    }

    internal Process Launch()
    {
        if(disposed || started || executable==null)throw new InvalidOperationException();
        var setup=new ProcessStartInfo(Path.Combine(path,"tosu.exe")){
            WorkingDirectory=path,UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden
        };
        // pkg/native extraction also belongs outside the signed folder and stays on the installation volume.
        setup.Environment["TEMP"]=setup.Environment["TMP"]=Path.Combine(path,"temp");
        // Pinned v4.27.0 otherwise queries latest releases even when ENABLE_AUTOUPDATE=false.
        // This child-only startup branch still initializes the same server and osu! watchers.
        // It is not a network sandbox: the upstream reader may still fetch missing game offsets.
        setup.Environment["NODE_ENV"]="development";
        foreach(string name in new[]{"NODE_OPTIONS","NODE_PATH","PKG_EXECPATH","NODE_EXTRA_CA_CERTS","NODE_DEBUG","DOTENV_CONFIG_PATH"})
            setup.Environment.Remove(name);
        try{
            var child=Process.Start(setup)??throw new IOException("tosu did not start.");
            started=true;
            return child;
        }finally{executable.Dispose();executable=null;}
    }

    // Only a confirmed exit of the exact owned PID permits cleanup of a started runtime.
    internal void Retire(bool verifiedExit)
    {
        if(disposed)return;
        disposed=true;
        executable?.Dispose();executable=null;
        DisposeGuards(writableGuards);
        try{
            // The guard chain has to include the fresh run directory. If opening it ever failed,
            // don't touch a possibly substituted folder. Other run folders are never swept.
            if((!started || verifiedExit) && guards.Count>0 && IsSafeOwnedTree())
            {
                var runGuard=guards[^1];
                guards.RemoveAt(guards.Count-1);
                runGuard.Dispose();
                Directory.Delete(path,recursive:true);
            }
        }catch(IOException){}catch(UnauthorizedAccessException){}
        finally{
            DisposeGuards(guards);
            if(!started || verifiedExit)slot.Release();
            slot.Dispose();
        }
    }

    public void Dispose()=>Retire(verifiedExit:false);

    bool IsSafeOwnedTree()
    {
        string actual=Path.GetFullPath(path);
        string leaf=Path.GetFileName(actual);
        if(!AllGuardsIntact || !string.Equals(actual,path,StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(actual),parent,StringComparison.OrdinalIgnoreCase) ||
            !leaf.StartsWith("run-",StringComparison.Ordinal) || leaf.Length!=61 ||
            leaf[28]!='-' || !leaf.AsSpan(4,24).ToString().All(Uri.IsHexDigit) ||
            !Guid.TryParseExact(leaf.AsSpan(29),"N",out _))return false;
        int entries=0;
        var pending=new Stack<(string Folder,int Depth)>();
        pending.Push((actual,0));
        while(pending.TryPop(out var folder)){
            if(folder.Depth>20 || (File.GetAttributes(folder.Folder)&FileAttributes.ReparsePoint)!=0)return false;
            foreach(string item in Directory.EnumerateFileSystemEntries(folder.Folder)){
                if(++entries>4096)return false;
                string full=Path.GetFullPath(item);
                if(!full.StartsWith(actual+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return false;
                var flags=File.GetAttributes(full);
                if((flags&(FileAttributes.ReparsePoint|FileAttributes.Device))!=0)return false;
                if((flags&FileAttributes.Directory)!=0)pending.Push((full,folder.Depth+1));
            }
        }
        return true;
    }

    static void CreatePrivateRun(string path)
    {
        using var identity=WindowsIdentity.GetCurrent();
        var user=identity.User??throw new IOException("Не удалось определить владельца рабочей папки tosu.");
        var security=new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(true,false);
        security.AddAccessRule(new FileSystemAccessRule(user,FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        var pin=GCHandle.Alloc(security.GetSecurityDescriptorBinaryForm(),GCHandleType.Pinned);
        try{
            var init=new NativeSecurityAttributes {
                Length=Marshal.SizeOf<NativeSecurityAttributes>(),Descriptor=pin.AddrOfPinnedObject()
            };
            // Same atomic create as an ordinary directory; never applies our ACL to an existing path.
            if(!CreateDirectoryPrivate(path,ref init))throw new IOException("Не удалось создать новую рабочую папку tosu.");
        }finally{pin.Free();}
    }

    // The creation path marks this only after taking an exact non-reparse guard on the run.
    bool AllGuardsIntact=>guards.Count>0 && !guards[^1].IsInvalid && !guards[^1].IsClosed && runGuarded;
    bool runGuarded;

    static void GuardChain(string directory,List<SafeFileHandle> handles)
    {
        var down=new Stack<string>();
        for(DirectoryInfo? d=new(directory);d!=null;d=d.Parent)down.Push(d.FullName);
        while(down.TryPop(out var path))handles.Add(GuardDirectory(path));
    }
    static void DisposeGuards(List<SafeFileHandle> handles)
    {
        for(int i=handles.Count-1;i>=0;i--)handles[i].Dispose();
        handles.Clear();
    }

    const uint OpenExisting=3, ShareRead=1, ShareWrite=2, GenericRead=0x80000000,
        NoFollow=0x00200000, BackupSemantics=0x02000000, AttributeTagInfo=9, ReadAttributes=0x80;
    static SafeFileHandle GuardDirectory(string directory)=>CheckedHandle(directory,ReadAttributes,ShareRead|ShareWrite,true);
    static FileStream ReadRegular(string file)
    {
        var handle=CheckedHandle(file,GenericRead,ShareRead,false);
        try{return new FileStream(handle,FileAccess.Read,128*1024,false);}
        catch{handle.Dispose();throw;}
    }
    static SafeFileHandle CheckedHandle(string path,uint access,uint share,bool directory)
    {
        var handle=CreateFile(path,access,share,IntPtr.Zero,OpenExisting,
            NoFollow|(directory?BackupSemantics:0),IntPtr.Zero);
        if(handle.IsInvalid || !GetFileInformationByHandleEx(handle,AttributeTagInfo,out var info,8) ||
            (info.Attributes&(FileAttributes.ReparsePoint|FileAttributes.Device))!=0 ||
            ((info.Attributes&FileAttributes.Directory)!=0)!=directory){
            var error=new Win32Exception(Marshal.GetLastWin32Error());
            handle.Dispose();
            throw new IOException("Файлы или папки tosu недоступны либо являются ссылками.",error);
        }
        var canonical=new StringBuilder(32768);
        uint reported=GetFinalPathNameByHandle(handle,canonical,(uint)canonical.Capacity,0);
        if(reported==0 || reported>=canonical.Capacity ||
            !string.Equals(canonical.ToString(),@"\\?\"+path,StringComparison.OrdinalIgnoreCase)){
            handle.Dispose();
            throw new IOException("Путь к файлам tosu изменился во время проверки.");
        }
        return handle;
    }

    [StructLayout(LayoutKind.Sequential)] struct NativeSecurityAttributes
    {
        public int Length; public IntPtr Descriptor; public int Inherit;
    }
    [StructLayout(LayoutKind.Sequential)] struct FileTagInfo { public FileAttributes Attributes;public uint Tag; }
    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    static extern SafeFileHandle CreateFile(string file,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",EntryPoint="CreateDirectoryW",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateDirectory(string path,IntPtr security);
    [DllImport("kernel32.dll",EntryPoint="CreateDirectoryW",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateDirectoryPrivate(string path,ref NativeSecurityAttributes security);
    [DllImport("kernel32.dll",EntryPoint="GetFinalPathNameByHandleW",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle file,StringBuilder path,uint size,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file,uint kind,out FileTagInfo info,uint size);
}
