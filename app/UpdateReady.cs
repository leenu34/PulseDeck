using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PulseDeck;

// The real WPF window and the hidden readiness fixture use the same singleton
// implementation. The fixture supplies an isolated name and never acquires the
// user's live PulseDeck mutex. Own/release the mutex on the same thread.
internal sealed class UpdateWindowGate : IDisposable
{
    internal const string GuiName = @"Local\PulseDeck.Unified.v1";
    readonly Mutex mutex;
    readonly int ownerThread=Environment.CurrentManagedThreadId;
    bool disposed;
    UpdateWindowGate(Mutex mutex) => this.mutex=mutex;
    internal bool IsOwnedByCaller=>!disposed&&ownerThread==Environment.CurrentManagedThreadId;

    internal static UpdateWindowGate? TryAcquire(string name)
    {
        var gate=new Mutex(false,name);
        bool acquired=false;
        try
        {
            try {acquired=gate.WaitOne(0);}
            catch(AbandonedMutexException){acquired=true;}
            return acquired?new UpdateWindowGate(gate):null;
        }
        finally {if(!acquired)gate.Dispose();}
    }

    public void Dispose()
    {
        if(disposed)return;
        if(!IsOwnedByCaller)throw new InvalidOperationException("The owning GUI thread must release its gate.");
        disposed=true;
        try {mutex.ReleaseMutex();}
        finally {mutex.Dispose();}
    }
}

internal enum CandidateReadyResult { Confirmed, NoReady, IdentityMismatch, InvalidProof, Unavailable }

// Local, one-use child bootstrap; no candidate path, secrets or pipe name in argv.
// Callers MUST hold the signed executable lease across Process.Start and can only
// start this after the authenticated original-exit proof. This transport by itself
// never creates a Process and has no updater entry point wired into production WPF.
internal sealed class UpdateReadyChannel : IDisposable
{
    internal const string CandidateArgument="--pulsedeck-candidate-v1";
    internal const string ForwardCandidateArgument="--pulsedeck-forwarded-candidate-v1";
    const string PipePrefix="PulseDeck.Ready.";
    const int BootSize=84, ReplySize=45;
    static readonly byte[] Magic="PDREADY1"u8.ToArray();
    readonly byte[] boot=new byte[BootSize];
    readonly NamedPipeServerStream pipe;
    int accepted;

    internal UpdateReadyChannel()
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        using var self=Process.GetCurrentProcess();
        Magic.CopyTo(boot,0);
        BinaryPrimitives.WriteInt32LittleEndian(boot.AsSpan(8,4),self.Id);
        BinaryPrimitives.WriteInt64LittleEndian(boot.AsSpan(12,8),self.StartTime.ToUniversalTime().Ticks);
        string suffix=Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Encoding.ASCII.GetBytes(suffix).CopyTo(boot,20);
        RandomNumberGenerator.Fill(boot.AsSpan(52,32));
        pipe=new NamedPipeServerStream(PipePrefix+suffix,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,256,256);
    }

    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle,out uint pid);

    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle,out uint pid);

    // To be called from the launcher holding its own Process handle for the verified
    // child. The package identity is independently fixed by that caller, never by
    // this pipe. The child must also still be alive when acknowledgement arrives.
    // Product callers persist the authenticated candidate's accepted floor through
    // this hook. Refusal, exception or deadline failure sends no ACK. A durable
    // floor already committed before a lost ACK is deliberately not rolled back.
    internal async Task<CandidateReadyResult> WaitForReadyAsync(Process child,TimeSpan limit,CancellationToken token,
        Func<CancellationToken,Task<bool>>? beforeAcknowledgement=null)
    {
        if(Interlocked.Exchange(ref accepted,1)!=0)return CandidateReadyResult.Unavailable;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(limit);
        var ct=deadline.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            if(child.HasExited)return CandidateReadyResult.NoReady;
            int childPid=child.Id;
            long childTicks=child.StartTime.ToUniversalTime().Ticks;
            var input=child.StandardInput.BaseStream;
            await input.WriteAsync(boot,ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
            await input.FlushAsync(ct).WaitAsync(ct).ConfigureAwait(false);
            await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint attached)||attached!=(uint)childPid||child.HasExited)
                return CandidateReadyResult.IdentityMismatch;
            byte[] authorization=MakePacket(3,childPid,childTicks,boot);
            try
            {
                await pipe.WriteAsync(authorization,ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
                await pipe.FlushAsync(ct).WaitAsync(ct).ConfigureAwait(false);
            }
            finally{CryptographicOperations.ZeroMemory(authorization);}
            byte[] ready=new byte[ReplySize];
            byte[] expected=MakePacket(1,childPid,childTicks,boot);
            try
            {
                await pipe.ReadExactlyAsync(ready,ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
                if(!CryptographicOperations.FixedTimeEquals(ready,expected))return CandidateReadyResult.InvalidProof;
                ct.ThrowIfCancellationRequested();
                if(child.HasExited)return CandidateReadyResult.NoReady;
                if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out attached)||attached!=(uint)childPid)
                    return CandidateReadyResult.IdentityMismatch;

                if(beforeAcknowledgement!=null&&
                    !await beforeAcknowledgement(ct).WaitAsync(ct).ConfigureAwait(false))
                    return CandidateReadyResult.Unavailable;

                ct.ThrowIfCancellationRequested();
                if(child.HasExited)return CandidateReadyResult.NoReady;
                if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out attached)||attached!=(uint)childPid||
                    child.StartTime.ToUniversalTime().Ticks!=childTicks)
                    return CandidateReadyResult.IdentityMismatch;
                byte[] ack=MakePacket(2,childPid,childTicks,boot);
                try
                {
                    await pipe.WriteAsync(ack,ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
                    await pipe.FlushAsync(ct).WaitAsync(ct).ConfigureAwait(false);
                    return child.HasExited?CandidateReadyResult.NoReady:CandidateReadyResult.Confirmed;
                }
                finally{CryptographicOperations.ZeroMemory(ack);}
            }
            finally{CryptographicOperations.ZeroMemory(ready);CryptographicOperations.ZeroMemory(expected);}
        }
        catch(OperationCanceledException){return CandidateReadyResult.NoReady;}
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or NotSupportedException or CryptographicException or
            System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {return CandidateReadyResult.Unavailable;}
    }

    // Parent proof arrives before the candidate displays even its ordinary launch UI.
    // Fixture callers use either this two-phase API or the inert SendReadyAsync wrapper.
    internal static async Task<ReadySession?> AuthorizeCandidateAsync(Stream inheritedInput,
        TimeSpan limit,CancellationToken token,Func<Process,bool>? verifyParentImage=null)
    {
        if(!OperatingSystem.IsWindows())return null;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(limit);
        var ct=deadline.Token;
        byte[]? raw=new byte[BootSize];
        NamedPipeClientStream? client=null;
        try
        {
            await inheritedInput.ReadExactlyAsync(raw,ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
            if(!TryBootstrap(raw,out int peer,out long peerTicks,out string suffix))return null;
            using var self=Process.GetCurrentProcess();
            if(peer==self.Id)return null;
            client=new NamedPipeClientStream(".",PipePrefix+suffix,PipeDirection.InOut,
                PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(ct).ConfigureAwait(false);
            if(!GetNamedPipeServerProcessId(client.SafePipeHandle,out uint attached)||attached!=(uint)peer)return null;
            using var parent=Process.GetProcessById(peer);
            if(parent.HasExited||parent.StartTime.ToUniversalTime().Ticks!=peerTicks||parent.SessionId!=self.SessionId||
                (verifyParentImage!=null&&!verifyParentImage(parent)))return null;
            long ticks=self.StartTime.ToUniversalTime().Ticks;
            byte[] received=new byte[ReplySize];
            byte[] expected=MakePacket(3,self.Id,ticks,raw);
            try
            {
                await client.ReadExactlyAsync(received,ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
                if(!CryptographicOperations.FixedTimeEquals(received,expected))return null;
                var authorized=new ReadySession(client,raw,self.Id,ticks);
                client=null;raw=null;
                return authorized;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(received);CryptographicOperations.ZeroMemory(expected);
            }
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or ArgumentException or
            UnauthorizedAccessException or OperationCanceledException or NotSupportedException or
            System.ComponentModel.Win32Exception)
        {return null;}
        finally {client?.Dispose();if(raw!=null)CryptographicOperations.ZeroMemory(raw);}
    }

    internal static async Task<bool> SendReadyAsync(Stream inheritedInput,bool uiReady,UpdateWindowGate? guiGate,
        TimeSpan limit,CancellationToken token)
    {
        // Fixture's continuation may run off its STA; assert ownership before awaiting.
        if(!uiReady||guiGate?.IsOwnedByCaller!=true)return false;
        using var session=await AuthorizeCandidateAsync(inheritedInput,limit,token).ConfigureAwait(false);
        return session!=null&&await session.ConfirmVerifiedFixtureAsync(limit,token).ConfigureAwait(false);
    }

    internal sealed class ReadySession(NamedPipeClientStream client,byte[] bootstrap,int pid,long ticks):IDisposable
    {
        int consumed;
        internal Task<bool> ConfirmAfterRenderAsync(bool uiReady,UpdateWindowGate? guiGate,TimeSpan limit,CancellationToken token)
            => uiReady&&guiGate?.IsOwnedByCaller==true?ConfirmVerifiedFixtureAsync(limit,token):Task.FromResult(false);

        // Only reached through ConfirmAfterRenderAsync (production) or SendReadyAsync,
        // which establishes synthetic fixture gate ownership before its async continuations.
        internal async Task<bool> ConfirmVerifiedFixtureAsync(TimeSpan limit,CancellationToken token)
        {
            if(Interlocked.Exchange(ref consumed,1)!=0)return false;
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(limit);
            var ct=deadline.Token;
            byte[] packet=MakePacket(1,pid,ticks,bootstrap);
            byte[] reply=new byte[ReplySize];
            byte[] expected=MakePacket(2,pid,ticks,bootstrap);
            try
            {
                await client.WriteAsync(packet,ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
                await client.FlushAsync(ct).WaitAsync(ct).ConfigureAwait(false);
                await client.ReadExactlyAsync(reply,ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
                return CryptographicOperations.FixedTimeEquals(reply,expected);
            }
            catch(Exception ex) when(ex is IOException or OperationCanceledException or InvalidOperationException){return false;}
            finally
            {
                CryptographicOperations.ZeroMemory(packet);CryptographicOperations.ZeroMemory(reply);
                CryptographicOperations.ZeroMemory(expected);
            }
        }
        public void Dispose(){client.Dispose();CryptographicOperations.ZeroMemory(bootstrap);}
    }

    static bool TryBootstrap(byte[] bytes,out int peer,out long peerTicks,out string suffix)
    {
        peer=BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8,4));
        peerTicks=BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(12,8));
        suffix=Encoding.ASCII.GetString(bytes,20,32);
        return bytes.AsSpan(0,8).SequenceEqual(Magic)&&peer>0&&peerTicks>0&&peerTicks<=DateTime.MaxValue.Ticks&&
            suffix.All(x=>x is >= 'a' and <= 'f' or >= '0' and <= '9')&&bytes.AsSpan(52,32).IndexOfAnyExcept((byte)0)>=0;
    }

    static byte[] MakePacket(byte word,int pid,long ticks,byte[] bootstrap)
    {
        var packet=new byte[ReplySize];
        packet[0]=word;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(1,4),pid);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(5,8),ticks);
        Span<byte> material=stackalloc byte[65];
        bootstrap.AsSpan(0,52).CopyTo(material);
        packet.AsSpan(0,13).CopyTo(material[52..]);
        HMACSHA256.HashData(bootstrap.AsSpan(52,32),material,packet.AsSpan(13));
        CryptographicOperations.ZeroMemory(material);
        return packet;
    }

    public void Dispose()
    {pipe.Dispose();CryptographicOperations.ZeroMemory(boot);}
}