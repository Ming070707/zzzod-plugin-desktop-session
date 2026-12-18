using System;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Threading;

// Windows Core Audio, 只访问播放会话。接口按 Windows SDK 的 vtable 顺序声明。
internal static class Playback {
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class Devices {}
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices {
        void EnumAudioEndpoints(int flow, uint state, out IEndpoints endpoints);
    }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEndpoints {
        void GetCount(out int count);
        void Item(int index, out IEndpoint device);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEndpoint {
        void Activate(ref Guid iid, uint context, IntPtr options, [MarshalAs(UnmanagedType.IUnknown)] out object manager);
    }
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IManager {
        void GetAudioSessionControl();
        void GetSimpleAudioVolume();
        void GetSessionEnumerator(out ISessions sessions);
    }
    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISessions {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IControl {
        void GetState(out int state);
        void GetDisplayName();
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out int pid);
    }
    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IVolume {
        void SetMasterVolume(float level, IntPtr context);
        void GetMasterVolume(out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, IntPtr context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }
    static void Release(object obj) { if(obj!=null) Marshal.ReleaseComObject(obj); }
    internal static void Visit(int target, Action<string,IVolume> visit) {
        Scan(target,delegate(string key,string id,IVolume volume) {visit(id,volume);});
    }
    internal static void Scan(int target, Action<string,string,IVolume> visit) {
        var devices=(IDevices)new Devices();
        IEndpoints endpoints=null;
        try {
            devices.EnumAudioEndpoints(0,1,out endpoints);
            int count;
            endpoints.GetCount(out count);
            for(int i=0;i<count;i++) {
                IEndpoint endpoint=null;
                ISessions sessions=null;
                object manager=null;
                try {
                    endpoints.Item(i,out endpoint);
                    Guid iid=typeof(IManager).GUID;
                    endpoint.Activate(ref iid,23,IntPtr.Zero,out manager);
                    ((IManager)manager).GetSessionEnumerator(out sessions);
                    int n;
                    sessions.GetCount(out n);
                    for(int j=0;j<n;j++) {
                        object item=null;
                        try {
                            sessions.GetSession(j,out item);
                            var control=(IControl)item;
                            int pid;
                            // S_OK 才是单个进程独占的会话。跳过共享和系统声音。
                            if(control.GetProcessId(out pid)!=0 || pid!=target || pid<=0) continue;
                            string key,id;
                            control.GetSessionIdentifier(out key);
                            control.GetSessionInstanceIdentifier(out id);
                            visit(key,id,(IVolume)item);
                        } catch(COMException) { /* 正在关闭的流，下一轮重新枚举 */ }
                        finally { Release(item); }
                    }
                } catch(COMException) { /* 切换播放设备时端点可能已失效 */ }
                finally { Release(sessions); Release(manager); Release(endpoint); }
            }
        } finally { Release(endpoints); Release(devices); }
    }
}

// 只跟踪本进程实际改过的独占流。实例号可能改变，逻辑会话可在同一设备上延续。
internal sealed class MuteState {
    readonly Dictionary<string,string> changed=new Dictionary<string,string>();
    readonly HashSet<string> preserved=new HashSet<string>();
    internal bool Pending { get { return changed.Count!=0; } }
    internal bool Owns(string id) { return changed.ContainsKey(id); }

    internal void Apply(string key,string id,bool background,HashSet<string> live,Func<bool> get,Action<bool> set) {
        bool muted=get();
        // 仅当旧实例消失，而且新流未被标记为用户原先静音时，移交恢复责任。
        if(!Owns(id) && !preserved.Contains(id) && !String.IsNullOrEmpty(key)) {
            string old=null;
            foreach(var pair in changed) {
                if(pair.Value==key && !live.Contains(pair.Key)) {
                    if(old!=null) { old=null; break; }
                    old=pair.Key;
                }
            }
            if(old!=null) { changed.Remove(old); changed[id]=key; }
        }
        if(background) {
            if(!muted) {
                set(true);
                preserved.Remove(id);
                changed[id]=key;
            } else if(!Owns(id)) preserved.Add(id);
        } else if(Owns(id)) {
            if(muted) set(false);
            if(!get()) changed.Remove(id);
        } else if(muted) preserved.Add(id);
        else preserved.Remove(id);
    }
    internal void Apply(string id,bool bg,Func<bool> get,Action<bool> set) {
        Apply(id,id,bg,new HashSet<string>{id},get,set);
    }
}

internal sealed class BackgroundAudio : IDisposable {
    readonly int pid;
    readonly IntPtr window;
    readonly Action<string> log;
    readonly MuteState states=new MuteState();
    readonly ManualResetEvent stop=new ManualResetEvent(false);
    readonly Thread worker;
    volatile bool parked;
    bool errorReported;
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);

    internal BackgroundAudio(int processId,IntPtr hwnd,Action<string> logger) {
        pid=processId;
        window=hwnd;
        log=logger;
        worker=new Thread(Run) {IsBackground=true, Name="Desktop session audio"};
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }

    internal bool Parked { set { parked=value; } }

    // 持有已静音会话的 COM 引用。即使播放暂停、枚举暂时为空，仍可对原实例执行恢复。
    sealed class Stream : IDisposable {
        internal readonly string Key,Id;
        IntPtr reference;
        internal Stream(string key,string id,Playback.IVolume volume) {
            Key=key; Id=id; reference=Marshal.GetIUnknownForObject(volume);
        }
        internal void Update(MuteState states,bool background,HashSet<string> live,Action<string> log) {
            object raw=Marshal.GetObjectForIUnknown(reference);
            try {
                var volume=(Playback.IVolume)raw;
                states.Apply(Key,Id,background,live,
                    delegate {bool mute; volume.GetMute(out mute); return mute;},
                    delegate(bool mute) {
                        volume.SetMute(mute,IntPtr.Zero);
                        bool actual; volume.GetMute(out actual);
                        if(actual!=mute) throw new COMException("Mute state mismatch");
                        log(mute ? "已静音分身播放会话" : "已恢复分身播放会话");
                    });
            } finally { Marshal.ReleaseComObject(raw); }
        }
        public void Dispose() {
            if(reference!=IntPtr.Zero) { Marshal.Release(reference); reference=IntPtr.Zero; }
        }
    }
    readonly Dictionary<string,Stream> held=new Dictionary<string,Stream>();
    void Sync(bool background) {
        var live=new HashSet<string>();
        try {
            try {
                Playback.Scan(pid,delegate(string key,string id, Playback.IVolume volume) {
                    live.Add(id);
                    if(!held.ContainsKey(id)) held.Add(id,new Stream(key,id,volume));
                });
            } finally {
                // 暂时不在枚举中的流，只允许恢复，不额外静音。
                foreach(var s in held.Values) if(live.Contains(s.Id))
                    try { s.Update(states,background,live,log); } catch(COMException) {}
                if(!background) foreach(var s in held.Values)
                    if(!live.Contains(s.Id) && states.Owns(s.Id))
                        try { s.Update(states,false,live,log); } catch(COMException) {}
                foreach(string id in new List<string>(held.Keys)) if(!states.Owns(id)) {
                    held[id].Dispose();
                    held.Remove(id);
                }
            }
            errorReported=false;
        } catch(Exception ex) {
            if(!errorReported) log("分身音频控制失败："+ex.GetType().Name);
            errorReported=true;
        }
    }

    internal static bool ShouldMute(bool parked, bool foreground, bool minimized, bool visible) {
        return parked || !foreground || minimized || !visible;
    }
    void Run() {
        bool wasBackground=false;
        int ticks=0;
        try {
            do {
                bool background=ShouldMute(parked,GetForegroundWindow()==window,IsIconic(window),IsWindowVisible(window));
                // 切换窗口立即处理。定期补查稍后创建的流和新接入的播放设备。
                if(background!=wasBackground || (ticks<=0 && (background || states.Pending))) {
                    Sync(background);
                    wasBackground=background;
                    ticks=background ? 6 : 4;
                }
                ticks--;
            } while(!stop.WaitOne(80));
        } catch(Exception ex) { log("分身音频监控中止："+ex.GetType().Name); }
        finally {
            if(states.Pending) Sync(false);
            foreach(var s in held.Values) s.Dispose();
            held.Clear();
        }
    }
    public void Dispose() {
        stop.Set();
        if(worker.Join(2000)) stop.Dispose();
    }
}
