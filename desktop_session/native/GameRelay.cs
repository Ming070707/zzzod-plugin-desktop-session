using System;
using System.Diagnostics;
using System.Threading;
using System.Runtime.InteropServices;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows.Forms;

// 只取指定游戏进程树的播放信号，不打开录音设备。
public static class GameRelay {
    [StructLayout(LayoutKind.Sequential,Pack=2)]
    struct Wave {
        public ushort tag,channels;
        public int rate,bytes;
        public ushort align,bits,extra;
    }
    [StructLayout(LayoutKind.Explicit,Size=24)]
    struct Variant {
        [FieldOffset(0)] public ushort type;
        [FieldOffset(8)] public int size;
        [FieldOffset(16)] public IntPtr data;
    }
    [ComImport,Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Client {
        void Initialize(int mode,uint flags,long duration,long period,ref Wave wave,IntPtr session);
        void Size();void Latency();void Padding();void Supported();void Mix();void Period();
        void Start();void Stop();void Reset();void Event(IntPtr ev);
        void Service(ref Guid id,[MarshalAs(UnmanagedType.IUnknown)]out object instance);
    }
    [ComImport,Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Packets {
        void Buffer(out IntPtr p,out int frames,out int flags,IntPtr position,IntPtr time);
        void Release(int frames);
        void Next(out int frames);
    }
    [ComImport,Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface Operation {
        void Result(out int hr,[MarshalAs(UnmanagedType.IUnknown)]out object obj);
    }
    [ComVisible(true),Guid("41D949AB-9862-444A-80F6-C261334DA5EB"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface Callback {
        [PreserveSig] int Completed(Operation op);
    }
    [ComVisible(true),Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] public interface Agile {}
    [ComVisible(true),ClassInterface(ClassInterfaceType.None)]
    public sealed class Done : Callback, Agile {
        internal object obj;
        internal int code;
        internal readonly ManualResetEvent ready=new ManualResetEvent(false);
        public int Completed(Operation op) {
            try {op.Result(out code,out obj);} catch(Exception e){code=Marshal.GetHRForException(e);}
            finally { ready.Set(); }
            return 0;
        }
    }
    [DllImport("Mmdevapi.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int ActivateAudioInterfaceAsync(string path,ref Guid iid,ref Variant param,Callback callback,out Operation op);

    static Client Open(int pid) {
        var waiter=new Done();
        Guid iid=typeof(Client).GUID;
        var param=new Variant{type=65,size=12,data=Marshal.AllocCoTaskMem(12)};
        Operation op=null;
        try {
            Marshal.Copy(new int[]{1,pid,0},0,param.data,3);
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(@"VAD\Process_Loopback",ref iid,ref param,waiter,out op));
            if(!waiter.ready.WaitOne(4000))throw new TimeoutException();
            waiter.ready.Dispose();
            Marshal.ThrowExceptionForHR(waiter.code);
            return (Client)waiter.obj;
        } finally {
            Marshal.FreeCoTaskMem(param.data);
            if(op!=null)Marshal.ReleaseComObject(op);
        }
    }
    internal static void Read(Process game,Func<bool> keep,Action<short[],int> play) {
        var wave=new Wave{tag=1,channels=2,rate=48000,bytes=192000,align=4,bits=16};
        Client cl=Open(game.Id);
        object stream=null;
        try {
            cl.Initialize(0,0x20000|0x80000000,1000000,0,ref wave,IntPtr.Zero);
            Guid iid=typeof(Packets).GUID;
            cl.Service(ref iid,out stream);
            var cap=(Packets)stream;
            short[] buf=new short[48000];
            cl.Start();
            try {
                while(keep()){
                    int n;
                    cap.Next(out n);
                    if(n==0) {Thread.Sleep(6); continue;}
                    IntPtr ptr;int flags;
                    cap.Buffer(out ptr,out n,out flags,IntPtr.Zero,IntPtr.Zero);
                    try {
                        if(n<=0 || n>buf.Length/2)continue;
                        if((flags&2)!=0)Array.Clear(buf,0,n*2);
                        else Marshal.Copy(ptr,buf,0,n*2);
                    }finally{cap.Release(n);}
                    play(buf,n*2);
                }
            }finally{cl.Stop();}
        }finally{
            if(stream!=null)Marshal.ReleaseComObject(stream);
            Marshal.ReleaseComObject(cl);
        }
    }

    // waveOut 默认播放设备。最多缓存 5 个短缓冲，切出时立刻清空本进程的队列。
    sealed class Speaker : IDisposable {
        [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr handle,int device,ref Wave format,IntPtr cb,IntPtr user,uint flags);
        [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr h,IntPtr b,int n);
        [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr h,IntPtr b,int n);
        [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr h,IntPtr b,int n);
        [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr h);
        readonly IntPtr[] blocks=new IntPtr[5];
        IntPtr h;
        int current;
        // 仅编译 x64，WAVEHDR 在 x64 上为 48 字节。
        const int header=48,limit=9600;
        internal Speaker() {
            var fmt=new Wave{tag=1,channels=2,rate=48000,bytes=192000,align=4,bits=16};
            if(IntPtr.Size!=8 || waveOutOpen(out h,-1,ref fmt,IntPtr.Zero,IntPtr.Zero,0)!=0)
                throw new IOException("无法打开播放设备");
        }
        internal void Send(byte[] data,int size) {
            if(size<4 || size>limit || size%4!=0)throw new InvalidDataException();
            IntPtr b=blocks[current];
            if(b==IntPtr.Zero) {
                blocks[current]=b=Marshal.AllocHGlobal(header+limit);
                Marshal.Copy(new byte[header],0,b,header);
                Marshal.WriteIntPtr(b,IntPtr.Add(b,header));
                Marshal.WriteInt32(b,8,limit);
                if(waveOutPrepareHeader(h,b,header)!=0)throw new IOException("准备播放失败");
            }
            if((Marshal.ReadInt32(b,24)&16)!=0)return;
            Marshal.WriteInt32(b,8,size);
            Marshal.Copy(data,0,IntPtr.Add(b,header),size);
            if(waveOutWrite(h,b,header)!=0)throw new IOException("播放失败");
            current=(current+1)%blocks.Length;
        }
        public void Dispose() {
            if(h==IntPtr.Zero)return;
            waveOutReset(h);
            foreach(IntPtr b in blocks) if(b!=IntPtr.Zero && waveOutUnprepareHeader(h,b,header)==0)
                Marshal.FreeHGlobal(b);
            waveOutClose(h);h=IntPtr.Zero;
        }
    }
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,out int pid);
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,out int pid);
    static bool Peer(PipeStream pipe,int session,bool server) {
        int pid;
        if(!(server?GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid):GetNamedPipeServerProcessId(pipe.SafePipeHandle,out pid)))return false;
        using(var p=Process.GetProcessById(pid))
            return p.SessionId==session && String.Equals(p.MainModule.FileName,Application.ExecutablePath,StringComparison.OrdinalIgnoreCase);
    }
    static string Name(string token) { return "OneDragon.GameSound."+token; }
    static Process Game(int id) {
        foreach(var p in Process.GetProcessesByName("ZenlessZoneZero")) {
            if(p.SessionId==id)return p;
            p.Dispose();
        }
        return null;
    }
    static bool StillPlaying(int sid,int pid) {
        using(var p=Game(sid))return p!=null && p.Id==pid;
    }

    // 客户端只连接本机同一程序的随机通道。没有收到前台播放请求时不打开游戏音频。
    static void Inside(int id,string token) {
        if(id<=0 || id!=Native.Self || id==Native.WTSGetActiveConsoleSessionId() || !SystemInformation.TerminalServerSession)return;
        using(var pipe=new NamedPipeClientStream(".",Name(token),PipeDirection.InOut,PipeOptions.None,TokenImpersonationLevel.Identification)) {
            pipe.Connect(5000);
            if(!Peer(pipe,(int)Native.WTSGetActiveConsoleSessionId(),false))return;
            var bytes=new byte[9600];
            var writer=new BinaryWriter(pipe);
            using(var game=Game(id)) {
                if(game==null)return;
                while(pipe.ReadByte()==1 && StillPlaying(id,game.Id)) {
                    bool more=true;
                    var clock=Stopwatch.StartNew();
                    Read(game,delegate{
                        if(!more)return false;
                        if(clock.ElapsedMilliseconds<300)return true;
                        clock.Restart();
                        if(!StillPlaying(id,game.Id))throw new EndOfStreamException();
                        return true;
                    },delegate(short[] data,int n) {
                        if(n<=0 || n>4800)throw new InvalidDataException();
                        Buffer.BlockCopy(data,0,bytes,0,n*2);
                        writer.Write(n*2);
                        writer.Write(bytes,0,n*2);
                        more=pipe.ReadByte()==1;
                    });
                }
            }
        }
    }
    static bool permitMissing=true;
    static bool NativeIdle(int host) {
        bool found=false,healthy=true,blocked=false;
        Playback.Visit(host,delegate(string key,Playback.IVolume volume){
            int state;bool muted;float level;
            ((Playback.IControl)volume).GetState(out state);
            volume.GetMute(out muted);volume.GetMasterVolume(out level);
            found=true;
            // 已有活跃的 RDP 输出，或用户静音/调低过音量时不接管。
            if(muted || level<0.999f)blocked=true;
            if(state==1)healthy=false;
        });
        if(found)permitMissing=!blocked;
        return permitMissing && healthy;
    }

    static bool Front(IntPtr win) {
        return Native.GetForegroundWindow()==win && !Native.IsIconic(win)
            && SystemInformation.VirtualScreen.IntersectsWith(Area(win));
    }
    [StructLayout(LayoutKind.Sequential)] struct Bounds { public int l,t,r,b; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr win,out Bounds bounds);
    static System.Drawing.Rectangle Area(IntPtr win) {
        Bounds b;
        return GetWindowRect(win,out b) ? System.Drawing.Rectangle.FromLTRB(b.l,b.t,b.r,b.b) : System.Drawing.Rectangle.Empty;
    }
    static void Listen(Process host,int id) {
        var win=host.MainWindowHandle;
        if(win==IntPtr.Zero || host.SessionId!=Native.Self || Native.WTSGetActiveConsoleSessionId()!=Native.Self ||
           !host.ProcessName.StartsWith("DesktopSession-",StringComparison.Ordinal) ||
           !String.Equals(Path.GetDirectoryName(host.MainModule.FileName),Entry.LogDir.TrimEnd(Path.DirectorySeparatorChar),StringComparison.OrdinalIgnoreCase) ||
           !host.MainWindowTitle.StartsWith("桌面分身") || id<=0 || id!=Native.Child())return;
        int idle=0;
        while(!host.HasExited && Native.Child()==id) {
            if(!Native.InSession("ZenlessZoneZero",id))return;
            if(Front(win) && NativeIdle(host.Id))idle++;
            else idle=0;
            if(idle>=6)break;
            Thread.Sleep(450);
        }
        if(host.HasExited || Native.Child()!=id)return;
        var acl=new PipeSecurity();
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.FullControl,AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,PipeAccessRights.FullControl,AccessControlType.Allow));
        string token=Guid.NewGuid().ToString("N");
        using(var pipe=new NamedPipeServerStream(Name(token),PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous,16384,16384,acl)) {
            Entry.Log("正在检查分身游戏声音");
            var connected=pipe.BeginWaitForConnection(null,null);
            Entry.Dispatch(id,token,false,true);
            if(!connected.AsyncWaitHandle.WaitOne(12000))return;
            pipe.EndWaitForConnection(connected);
            if(!Peer(pipe,id,true))return;
            var reader=new BinaryReader(pipe);
            var buf=new byte[9600];
            while(!host.HasExited && id==Native.Child() && Native.InSession("ZenlessZoneZero",id)) {
                if(!Front(win) || !NativeIdle(host.Id)) {Thread.Sleep(180);continue;}
                using(var speaker=new Speaker()) {
                    var watch=Stopwatch.StartNew();
                    pipe.WriteByte(1);
                    bool playing=false;
                    for(;;) {
                        int size=reader.ReadInt32();
                        if(size<4 || size>buf.Length || size%4!=0)throw new InvalidDataException();
                        for(int pos=0;pos<size;){
                            int n=pipe.Read(buf,pos,size-pos);
                            if(n<=0)throw new EndOfStreamException();
                            pos+=n;
                        }
                        bool ok=Front(win);
                        if(ok && watch.ElapsedMilliseconds>=200) {
                            ok=!host.HasExited && NativeIdle(host.Id);
                            watch.Restart();
                        }
                        pipe.WriteByte(ok?(byte)1:(byte)0);
                        if(!ok)break;
                        speaker.Send(buf,size);
                        if(!playing) { Entry.Log("远程音频空闲，已启用前台游戏声音"); playing=true; }
                    }
                }
                Entry.Log("已暂停前台游戏声音");
            }
        }
    }

    internal static int Run(string[] args) {
        if(!Native.Admin || args.Length!=3)return 2;
        int result=0;
        var worker=new Thread(new ThreadStart(delegate{
            try {
                int id,pid;Guid ticket;
                if(!int.TryParse(args[1],out id) || id<=0)return;
                if(args[0]=="--game-sound" && Guid.TryParseExact(args[2],"N",out ticket))Inside(id,args[2]);
                if(args[0]=="--listen" && int.TryParse(args[2],out pid) && pid>0)
                    using(var host=Process.GetProcessById(pid))Listen(host,id);
            } catch(EndOfStreamException) {}
              catch(IOException error) {Entry.Log("游戏声音通道已关闭 "+error.HResult);}
              catch(Exception ex){ Entry.Log("游戏声音不可用 "+ex.GetType().Name);result=1; }
        }));
        worker.SetApartmentState(ApartmentState.MTA); worker.Start();worker.Join();
        return result;
    }
}
