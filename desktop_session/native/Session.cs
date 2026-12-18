using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Native {
    [DllImport("user32.dll")] internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr hwnd);
    [DllImport("wtsapi32.dll", SetLastError=true)] internal static extern bool WTSIsChildSessionsEnabled(out bool enabled);
    [DllImport("wtsapi32.dll", SetLastError=true)] internal static extern bool WTSEnableChildSessions(bool enabled);
    [DllImport("wtsapi32.dll", SetLastError=true)] static extern bool WTSGetChildSessionId(out uint id);
    [DllImport("wtsapi32.dll", SetLastError=true)] internal static extern bool WTSLogoffSession(IntPtr server, int id, bool wait);
    [DllImport("kernel32.dll")] internal static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("user32.dll")] internal static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern IntPtr GetShellWindow();
    internal static int Self = Process.GetCurrentProcess().SessionId;
    internal static int Child() {
        uint id;
        if(!WTSGetChildSessionId(out id) || id==0 || id>=int.MaxValue || id==Self) return -1;
        // A cancelled Windows sign-in can leave a stale child ID after teardown.
        foreach(Process p in Process.GetProcessesByName("winlogon")) using(p)
            try {if(p.SessionId==id) return (int)id;} catch {}
        return -1;
    }
    internal static bool Admin { get {return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);} }
    internal static bool InSession(string name,int id) {
        if(id<=0 || id==Self || id==WTSGetActiveConsoleSessionId()) return false;
        foreach(Process p in Process.GetProcessesByName(name)) using(p)
            try { if(p.SessionId==id) return true; } catch(InvalidOperationException) {}
        return false;
    }
    internal static bool HasWorkspace(int id) {
        return InSession(Path.GetFileNameWithoutExtension(Application.ExecutablePath),id);
    }
    internal static bool ShellReady(int id) {
        return HasWorkspace(id) || InSession("explorer",id);
    }
}

[ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IExtended {
    void Put([In,MarshalAs(UnmanagedType.BStr)] string name, [In,MarshalAs(UnmanagedType.Struct)] ref object value);
    [return:MarshalAs(UnmanagedType.Struct)] object Get([In,MarshalAs(UnmanagedType.BStr)] string name);
}

internal class DesktopHost : AxHost {
    static readonly Guid RdpEvents = new Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
    internal event Action LoggedIn;
    internal event Action<int> Dropped;
    internal DesktopHost() : base("A0C63C30-F08D-4AB4-907C-34905D770C7D") { Dock=DockStyle.Fill; }
    static object Invoke(object obj, string key, BindingFlags kind, params object[] args) {
        return obj.GetType().InvokeMember(key,kind,null,obj,args);
    }
    static void Set(object obj,string key,object value) { Invoke(obj,key,BindingFlags.SetProperty,value); }
    object Read(string key) { return Invoke(GetOcx(), key, BindingFlags.GetProperty); }
    internal int ConnectionState { get { return Convert.ToInt32(Read("Connected")); } }
    internal string InitialProgram {
        get {return Convert.ToString(Invoke(Read("SecuredSettings2"),"StartProgram",BindingFlags.GetProperty));}
    }
    internal int AudioQuality {
        get {return Convert.ToInt32(Invoke(Read("AdvancedSettings8"),"AudioQualityMode",BindingFlags.GetProperty));}
    }
    internal void Configure(bool clean) {
        object c=GetOcx();
        Set(c,"Server","localhost");
        Set(c,"DesktopWidth",1920);
        Set(c,"DesktopHeight",1080);
        Set(c,"ColorDepth",32);
        object a=Read("AdvancedSettings7");
        Set(a,"RDPPort",Convert.ToInt32(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp","PortNumber",3389)));
        Set(a,"EnableCredSspSupport",true);
        Set(a,"SmartSizing",true);
        Set(a,"RedirectDrives",false);
        Set(a,"RedirectClipboard",false);
        object settings=Read("SecuredSettings2");
        Set(settings,"KeyboardHookMode",0);
        // 仅配置本机连接的下行声音，不启用麦克风重定向。
        Set(settings,"AudioRedirectionMode",0);
        Set(Read("AdvancedSettings8"),"AudioQualityMode",(uint)2);
        if(clean) {
            // 本次 RDP 连接专用的初始程序，不替换 Windows 系统或当前用户的 Shell。
            string path=Workspace.StartProgram(Application.ExecutablePath);
            Set(settings,"StartProgram",path);
            if(!String.Equals(path,InitialProgram,StringComparison.OrdinalIgnoreCase))
                throw new Exception("远程桌面控件未接受精简桌面设置。");
        }
        object yes=true;
        ((IExtended)c).Put("ConnectToChildSession",ref yes);
        ComEventsHelper.Combine(c,RdpEvents,3,new Action(delegate { if(LoggedIn!=null) LoggedIn(); }));
        ComEventsHelper.Combine(c,RdpEvents,4,new Action<int>(delegate(int reason) { if(Dropped!=null) Dropped(reason); }));
    }
    internal void Connect() { Invoke(GetOcx(),"Connect",BindingFlags.InvokeMethod); }
    internal void Disconnect() { if(ConnectionState!=0) Invoke(GetOcx(),"Disconnect",BindingFlags.InvokeMethod); }
}

internal static class Entry {
    internal static readonly string LogDir=AppDomain.CurrentDomain.BaseDirectory;
    internal static readonly string Root=Path.GetFullPath(Path.Combine(LogDir,"..",".."));
    internal static readonly string Python=Path.Combine(Root,@".venv\Scripts\python.exe");
    internal const string Wake=@"Local\OneDragon.DesktopSession.Show";
    internal static void Log(string msg) {
        try {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(Path.Combine(LogDir,"session.log"),DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")+"  ["+Native.Self+"] "+msg+Environment.NewLine,Encoding.UTF8);
        } catch {}
    }
    internal static string Report(string token) { return Path.Combine(LogDir,token+".txt"); }
    internal static void Dispatch(int id, string token, bool workspace=false, bool sound=false) {
        if(id<=0 || Native.Child()!=id || !(sound ? Native.InSession("ZenlessZoneZero",id) : Native.ShellReady(id))) throw new Exception("未找到本次分身，已取消启动。");
        string account=WindowsIdentity.GetCurrent().Name;
        dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
        service.Connect();
        dynamic root=service.GetFolder(@"\");
        dynamic def=service.NewTask(0);
        def.Principal.UserId=account;
        def.Principal.LogonType=3;
        def.Principal.RunLevel=!workspace && Native.Admin ? 1 : 0;
        def.Settings.AllowDemandStart=true;
        def.Settings.DisallowStartIfOnBatteries=false;
        def.Settings.StopIfGoingOnBatteries=false;
        def.Settings.ExecutionTimeLimit="PT0S";
        dynamic action=def.Actions.Create(0);
        action.Path=Application.ExecutablePath;
        action.WorkingDirectory=Root;
        action.Arguments=(workspace ? "--workspace " : sound ? "--game-sound " : "--inside ")+id+" "+token;
        string name="ZZZ-OneDragon-Session-"+token;
        dynamic task=root.RegisterTaskDefinition(name,def,2,account,null,3,null);
        try {
            if(Native.Child()!=id) throw new Exception("会话已改变，未启动。");
            if(task.RunEx(null,4,id,null)==null) throw new Exception("Windows 未启动任务。");
        } finally {
            try {root.DeleteTask(name,0);} catch(Exception e){ Log("临时任务清理失败 "+name+" "+e.Message); }
        }
    }
    static int Inside(string[] args) {
        int id; Guid key;
        if(args.Length!=3 || !int.TryParse(args[1],out id) || !Guid.TryParseExact(args[2],"N",out key)) return 2;
        try {
            if(!Native.Admin || id<=0 || id!=Native.Self || id==Native.WTSGetActiveConsoleSessionId() || !SystemInformation.TerminalServerSession)
                throw new Exception("进程不在指定分身，已取消启动。");
            CheckGame(id);
            foreach(string name in new[]{"python","pythonw"})
                foreach(var other in Process.GetProcessesByName(name)) using(other)
                    if(other.SessionId==id && other.MainWindowTitle.Contains("一条龙"))
                        throw new Exception("分身内已打开一条龙。");
            // 直接使用当前安装的解释器，不在第二个会话里触发启动器的更新。
            var info=new ProcessStartInfo(Python,"-m zzz_od.gui.app") {
                WorkingDirectory=Root, UseShellExecute=false, CreateNoWindow=true
            };
            info.EnvironmentVariables["PYTHONPATH"]=Path.Combine(Root,"src");
            info.EnvironmentVariables["PYTHONUTF8"]="1";
            info.EnvironmentVariables["OD_DESKTOP_RECEIPT"]=args[2];
            using(var gui=Process.Start(info)) {
                Log("已启动 GUI 进程 "+gui.Id);
                if(gui.WaitForExit(4000)) throw new Exception("一条龙提前退出，代码 "+gui.ExitCode);
            }
            return 0;
        } catch(Exception ex) {
            string msg="启动失败："+ex.GetBaseException().Message;
            Log(msg); try { File.WriteAllText(Report(args[2]),msg,Encoding.UTF8); } catch {}
            return 1;
        }
    }
    internal static void CheckGame(int allowed) {
        foreach(var p in Process.GetProcessesByName("ZenlessZoneZero")) using(p)
            if(p.SessionId!=allowed) throw new Exception("请先退出其他桌面的绝区零。");
    }
    [STAThread] static int Main(string[] args) {
        Native.SetProcessDPIAware();
        if(args.Length>0 && (args[0]=="--listen" || args[0]=="--game-sound"))return GameRelay.Run(args);
        if(args.Length>0 && args[0]=="--inside") return Inside(args);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try {
            if(args.Length>0 && args[0]=="--workspace") {
                int id; Guid ticket;
                if(args.Length!=3 || !int.TryParse(args[1],out id) || id!=Native.Self ||
                    !Guid.TryParseExact(args[2],"N",out ticket) ||
                    !Workspace.IsRemoteShell(0,id,Native.WTSGetActiveConsoleSessionId(),SystemInformation.TerminalServerSession)) return 2;
                using(var desk=new Workspace()) {
                    if(!Workspace.RetireNewShell()) {
                        Log("未能接管新分身桌面，保留普通桌面");
                        return 1;
                    }
                    Log("分身已正常退出普通桌面，启动精简桌面");
                    Application.Run(desk);
                }
                return 0;
            }
            // 仅在远程会话中充当桌面。管理员启动的 --inside 分支在上方单独处理。
            if(Workspace.IsRemoteShell(args.Length,Native.Self,Native.WTSGetActiveConsoleSessionId(),SystemInformation.TerminalServerSession)) {
                Log("精简桌面已启动");
                Application.Run(new Workspace());
                return 0;
            }
            if(!File.Exists(Python) || !File.Exists(Path.Combine(Root,@"src\zzz_od\gui\app.py")))
                throw new Exception("未找到当前一条龙的虚拟环境或 GUI 入口。请先运行官方启动器完成安装。");
            if(Native.Self!=Native.WTSGetActiveConsoleSessionId()) throw new Exception("请在本机主桌面运行。");
            bool clean=args.Length==0 || args[0]!="--regular";
            if(!Native.Admin) {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, clean ? "" : "--regular"){Verb="runas",UseShellExecute=true});
                return 0;
            }
            bool first;
            using(var show=new EventWaitHandle(false,EventResetMode.AutoReset,Wake,out first)) {
                if(!first) { show.Set(); return 0; }
                if(Native.Child()>0) throw new Exception("已有子会话，请先检查 BetterGI 或其他分身。不会接管现有会话。");
                CheckGame(-1);
                bool enabled;
                if(!Native.WTSIsChildSessionsEnabled(out enabled) || (!enabled && !Native.WTSEnableChildSessions(true)))
                    throw new Exception("无法启用 Windows 子会话。请确认系统版本支持桌面分身。");
                Application.Run(new Dashboard(show,clean));
            }
            return 0;
        } catch(Exception e) {
            Log(e.GetBaseException().Message);
            MessageBox.Show(e.GetBaseException().Message,"一条龙 · 桌面分身");
            return 1;
        }
    }
}
