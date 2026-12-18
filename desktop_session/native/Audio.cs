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
    interface IControl {
        void GetState(out int state);
        void GetDisplayName();
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier();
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
                            string id;
                            control.GetSessionInstanceIdentifier(out id);
                            visit(id,(IVolume)item);
                        } catch(COMException) { /* 正在关闭的流，下一轮重新枚举 */ }
                        finally { Release(item); }
                    }
                } catch(COMException) { /* 切换播放设备时端点可能已失效 */ }
                finally { Release(sessions); Release(manager); Release(endpoint); }
            }
        } finally { Release(endpoints); Release(devices); }
    }
}

// 只恢复本次实际静音的流，不改用户原有的静音设置或音量。
internal sealed class MuteState {
    readonly HashSet<string> changed=new HashSet<string>();
    internal bool Pending { get { return changed.Count!=0; } }
    internal void Apply(string id, bool background, Func<bool> get, Action<bool> set) {
        if(background) {
            if(!get()) {
                set(true);
                changed.Add(id);
            }
        } else if(changed.Contains(id)) {
            if(get()) set(false);
            changed.Remove(id);
        }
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

    void Sync(bool background) {
        try {
            Playback.Visit(pid,delegate(string id, Playback.IVolume volume) {
                states.Apply(id,background,
                    delegate { bool mute; volume.GetMute(out mute); return mute; },
                    delegate(bool mute) { volume.SetMute(mute,IntPtr.Zero); });
            });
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
                    ticks=10;
                }
                ticks--;
            } while(!stop.WaitOne(80));
        } catch(Exception ex) { log("分身音频监控中止："+ex.GetType().Name); }
        finally { if(states.Pending) Sync(false); }
    }
    public void Dispose() {
        stop.Set();
        if(worker.Join(2000)) stop.Dispose();
    }
}
