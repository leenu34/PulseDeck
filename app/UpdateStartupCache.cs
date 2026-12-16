using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PulseDeck.Waiter;

namespace PulseDeck;

// One disposable extraction cache for one verified forwarded process. No
// sweeping by name, no path from a request, and no removal if launch status or
// filesystem identity is uncertain. We do not defend against the account itself
// being compromised; e.g. administrators can change ownership.
internal sealed class UpdateStartupCache : IDisposable
{
    const uint ReadAttributes=0x80, ReadControl=0x20000, Delete=0x10000;
    const uint BackupSemantics=0x02000000, OpenReparsePoint=0x00200000;
    const uint DiskFile=1, OwnerAndDacl=5;
    const int FileObject=1, FileDispositionInfo=4, FileIdInfo=18;
    const int MaxEntries=256, MaxDepth=8;
    static readonly EnumerationOptions EnumerateAll=new()
    { RecurseSubdirectories=false, IgnoreInaccessible=false, AttributesToSkip=0 };

    readonly UpdateDirectoryPins parentPins;
    readonly SafeFileHandle runningPin;
    readonly SecurityIdentifier owner;
    readonly FileIdentity rootIdentity;
    Process? launched;
    bool launchAttempted, disposed;

    UpdateStartupCache(string directory,UpdateDirectoryPins parentPins,SafeFileHandle runningPin,
        SecurityIdentifier owner,FileIdentity rootIdentity)
    {
        BaseDirectory=directory;this.parentPins=parentPins;this.runningPin=runningPin;
        this.owner=owner;this.rootIdentity=rootIdentity;
    }

    internal string BaseDirectory {get;}
#if PULSEDECK_OTA_WPF_FIXTURE
    // Codes only: no SID, file name, path or environment value in CI.
    internal string HostedRetirementStatus {get;private set;}="NotAttempted";
#endif
    void TraceRetirement(string code)
    {
#if PULSEDECK_OTA_WPF_FIXTURE
        HostedRetirementStatus=code;
#endif
    }

    sealed class CacheRefusal(string code) : IOException(code)
    {
        internal string Code {get;}=code;
    }

    internal static UpdateStartupCache Create(string verifiedSiblingFolder)
    {
        string parent=Path.GetDirectoryName(verifiedSiblingFolder)??throw new InvalidDataException("No cache parent.");
        var pins=UpdateDirectoryPins.Open(parent);
        SafeFileHandle? pin=null;
        try
        {
            if(new DriveInfo(Path.GetPathRoot(parent)!).AvailableFreeSpace<256L*1024*1024)
                throw new IOException("Not enough space for isolated startup.");
            using var current=WindowsIdentity.GetCurrent();
            SecurityIdentifier user=current.User??throw new UnauthorizedAccessException("Unknown launch owner.");
            var acl=new DirectorySecurity();
            acl.SetOwner(user);
            acl.SetAccessRuleProtection(true,false);
            acl.AddAccessRule(new FileSystemAccessRule(user,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            string directory=Path.Combine(parent,".pulsedeck-run-"+Guid.NewGuid().ToString("N"));
            var descriptor=GCHandle.Alloc(acl.GetSecurityDescriptorBinaryForm(),GCHandleType.Pinned);
            try
            {
                var security=new SecurityAttributes
                { Size=Marshal.SizeOf<SecurityAttributes>(),Descriptor=descriptor.AddrOfPinnedObject() };
                // Create atomically with the private ACL; never adopt an existing name.
                if(!CreateDirectory(directory,ref security))
                    throw new IOException("Could not reserve a unique private startup cache.");
            }
            finally{descriptor.Free();}

            pin=OpenPinned(directory,false);
            var identity=Inspect(pin,directory,user,true,out bool directoryType);
            if(!directoryType)throw new IOException("The startup cache is not a directory.");
            return new(directory,pins,pin,user,identity);
        }
        catch
        {
            // If initial ownership or identity could not be established, leave it.
            pin?.Dispose();pins.Dispose();throw;
        }
    }

    internal Process? LaunchOnce(ProcessStartInfo spec)
    {
        if(disposed||launchAttempted||spec.UseShellExecute||
            !spec.Environment.TryGetValue("DOTNET_BUNDLE_EXTRACT_BASE_DIR",out var cache)||
            !string.Equals(cache,BaseDirectory,StringComparison.Ordinal))
            throw new InvalidOperationException("The private cache can launch exactly one direct process.");
        // If Process.Start throws after a possible launch, never guess that the
        // directory is unused. Only the exact returned OS process may prove exit.
        launchAttempted=true;
        launched=Process.Start(spec);
        return launched;
    }

    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        try
        {
            bool mayDelete=!launchAttempted||launched?.HasExited==true;
            runningPin.Dispose();
            if(mayDelete)TryRemoveVerifiedTree();
            else TraceRetirement("ChildExitUnconfirmed");
        }
        catch {TraceRetirement("ProcessStateUnconfirmed");}
        finally
        {
            runningPin.Dispose();launched?.Dispose();parentPins.Dispose();
        }
    }

    void TryRemoveVerifiedTree()
    {
        var entries=new List<SafeFileHandle>();
        var timer=Stopwatch.StartNew();
        try
        {
            // Only the leaf pin is traded for a DELETE handle. Its original
            // parent and ancestry remain pinned, and the reopened ID must match.
            Preflight(BaseDirectory,0,entries,timer);
            byte remove=1; // FILE_DISPOSITION_INFO is a one-byte BOOLEAN.
            for(int i=entries.Count-1;i>=0;i--)
            {
                if(timer.Elapsed>TimeSpan.FromSeconds(4))throw new CacheRefusal("CleanupBudget");
                if(!SetFileInformationByHandle(entries[i],FileDispositionInfo,ref remove,1))
                    throw new CacheRefusal((i==0?"Root":"Child")+"Disposition"+Marshal.GetLastPInvokeError());
                entries[i].Dispose(); // Child first; parent is never recursively deleted.
            }
            TraceRetirement("DispositionSetForAll");
        }
        catch(CacheRefusal ex){TraceRetirement(ex.Code);}
        catch(Exception ex){TraceRetirement("ManagedGuard"+(ex.HResult&0xffff));}
        finally {for(int i=entries.Count-1;i>=0;i--)entries[i].Dispose();}
    }

    void Preflight(string path,int depth,List<SafeFileHandle> entries,Stopwatch timer)
    {
        if(depth>MaxDepth||entries.Count>=MaxEntries||timer.Elapsed>TimeSpan.FromSeconds(4))
            throw new CacheRefusal("PreflightBudget");
        var item=OpenPinned(path,true,depth==0);
        entries.Add(item);
        var identity=Inspect(item,path,owner,depth==0,out bool isDirectory);
        if(identity.Volume!=rootIdentity.Volume||(depth==0&&(!isDirectory||!identity.Equals(rootIdentity))))
            throw new CacheRefusal(depth==0?"RootIdentityChanged":"ChildVolumeChanged");
        if(!isDirectory)return;
        foreach(string child in Directory.EnumerateFileSystemEntries(path,"*",EnumerateAll))
        {
            string leaf=Path.GetFileName(child);
            if(leaf.Length is <1 or >180||leaf is "." or ".."||leaf.EndsWith('.')||
                leaf.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('.' or '_' or '-' or '+'))||
                !string.Equals(Path.GetDirectoryName(child),path,StringComparison.OrdinalIgnoreCase))
                throw new CacheRefusal("ChildNameInvalid");
            Preflight(child,depth+1,entries,timer);
        }
    }

    static SafeFileHandle OpenPinned(string path,bool removal,bool root=true)
    {
        // Never follow a final-component reparse point. DELETE handles are
        // themselves non-share-delete, so inspected targets cannot be swapped.
        var handle=CreateFile(path,ReadAttributes|ReadControl|(removal?Delete:0),
            removal?FileShare.Read:FileShare.Read|FileShare.Write,IntPtr.Zero,FileMode.Open,
            BackupSemantics|OpenReparsePoint,IntPtr.Zero);
        if(!handle.IsInvalid)return handle;
        int code=Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new CacheRefusal((root?"Root":"Child")+"Pin"+code);
    }

    static FileIdentity Inspect(SafeFileHandle h,string expected,SecurityIdentifier owner,bool root,out bool directory)
    {
        string kind=root?"Root":"Child";
        if(GetFileType(h)!=DiskFile)throw new CacheRefusal(kind+"NotDisk");
        if(!GetFileInformationByHandle(h,out var basic))throw new CacheRefusal(kind+"Attributes"+Marshal.GetLastPInvokeError());
        if((basic.Attributes&(FileAttributes.ReparsePoint|FileAttributes.Device))!=0)
            throw new CacheRefusal(kind+"ReparseOrDevice");
        if(!GetFileInformationByHandleEx(h,FileIdInfo,out var identity,24))
            throw new CacheRefusal(kind+"FileId"+Marshal.GetLastPInvokeError());
        directory=(basic.Attributes&FileAttributes.Directory)!=0;
        if(!directory&&basic.Links!=1)throw new CacheRefusal("ChildHardLink");
        var name=new StringBuilder(32768);
        uint count=GetFinalPathNameByHandle(h,name,(uint)name.Capacity,0);
        if(count==0||count>=name.Capacity||
            !string.Equals(name.ToString(),@"\\?\"+expected,StringComparison.OrdinalIgnoreCase))
            throw new CacheRefusal(kind+"PathChanged");
        CheckOwnerOnly(h,owner,root);
        return identity;
    }

    static void CheckOwnerOnly(SafeFileHandle h,SecurityIdentifier owner,bool root)
    {
        uint result=GetSecurityInfo(h,FileObject,OwnerAndDacl,out _,IntPtr.Zero,out _,IntPtr.Zero,out var native);
        try
        {
            string kind=root?"Root":"Child";
            if(result!=0||native==IntPtr.Zero)throw new CacheRefusal(kind+"SecurityInfo"+result);
            uint len=GetSecurityDescriptorLength(native);
            if(len is <20 or >8192)throw new CacheRefusal(kind+"SecurityDescriptorSize");
            var bytes=new byte[(int)len];
            Marshal.Copy(native,bytes,0,bytes.Length);
            var acl=new RawSecurityDescriptor(bytes,0);
            var dacl=acl.DiscretionaryAcl;
            if(!owner.Equals(acl.Owner))
                throw new CacheRefusal(kind+(acl.Owner?.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)==true?
                    "AdminGroupOwner":"UnknownOwner"));
            if(dacl==null||dacl.Count==0||(acl.ControlFlags&ControlFlags.DiscretionaryAclPresent)==0||
                (root&&(acl.ControlFlags&ControlFlags.DiscretionaryAclProtected)==0))
                throw new CacheRefusal(kind+"DaclState");
            foreach(GenericAce entry in dacl)
                if(entry is not CommonAce ace||ace.IsCallback||ace.AceQualifier!=AceQualifier.AccessAllowed||
                    !owner.Equals(ace.SecurityIdentifier)||(root&&(ace.AceFlags&AceFlags.Inherited)!=0))
                    throw new CacheRefusal(kind+"DaclPrincipal");
        }
        finally {if(native!=IntPtr.Zero)_=LocalFree(native);}
    }

    [StructLayout(LayoutKind.Sequential)] struct SecurityAttributes
    {public int Size;public IntPtr Descriptor;public int InheritHandle;}
    [StructLayout(LayoutKind.Sequential)] struct FileIdentity : IEquatable<FileIdentity>
    {
        public ulong Volume,IdLow,IdHigh;
        public bool Equals(FileIdentity other)=>Volume==other.Volume&&IdLow==other.IdLow&&IdHigh==other.IdHigh;
    }
    [StructLayout(LayoutKind.Sequential)] struct NativeFileInfo
    {
        public FileAttributes Attributes;
        public uint CreatedLow,CreatedHigh,AccessLow,AccessHigh,WriteLow,WriteHigh,Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;
    }

    [DllImport("kernel32.dll",EntryPoint="CreateDirectoryW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateDirectory(string path,ref SecurityAttributes security);
    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFile(string path,uint access,FileShare share,IntPtr security,FileMode mode,
        uint flags,IntPtr template);
    [DllImport("kernel32.dll")] static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle,out NativeFileInfo info);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle,int kind,out FileIdentity identity,uint size);
    [DllImport("kernel32.dll",EntryPoint="GetFinalPathNameByHandleW",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle handle,StringBuilder name,uint size,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle,int kind,ref byte info,uint size);
    [DllImport("advapi32.dll")]
    static extern uint GetSecurityInfo(SafeFileHandle handle,int type,uint requested,out IntPtr owner,IntPtr group,
        out IntPtr dacl,IntPtr sacl,out IntPtr descriptor);
    [DllImport("advapi32.dll")] static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr allocation);
}
