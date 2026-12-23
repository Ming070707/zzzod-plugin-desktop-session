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
    internal static bool ShellReady(int id) {
        foreach (Process p in Process.GetProcessesByName("explorer")) using(p)
            try { if (p.SessionId == id) return true; } catch {}
        return false;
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
    internal void Configure(int width,int height) {
        object c=GetOcx();
        Set(c,"Server","localhost");
        Set(c,"DesktopWidth",width);
        Set(c,"DesktopHeight",height);
        Set(c,"ColorDepth",32);
        object a=Read("AdvancedSettings7");
        Set(a,"RDPPort",Convert.ToInt32(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp","PortNumber",3389)));
        Set(a,"EnableCredSspSupport",true);
        Set(a,"AuthenticationLevel",0);
        Set(a,"SmartSizing",true);
        Set(a,"RedirectDrives",false);
        Set(a,"RedirectClipboard",false);
        Set(Read("SecuredSettings2"),"KeyboardHookMode",0);
        object yes=true;
        ((IExtended)c).Put("ConnectToChildSession",ref yes);
        ComEventsHelper.Combine(c,RdpEvents,3,new Action(delegate { if(LoggedIn!=null) LoggedIn(); }));
        ComEventsHelper.Combine(c,RdpEvents,4,new Action<int>(delegate(int reason) { if(Dropped!=null) Dropped(reason); }));
    }
    // 仅在界面已把密码写入凭据管理器并启用自动登录时调用。
    internal void SetCredentials(string user,string password) {
        if(string.IsNullOrEmpty(user)) return;
        object c=GetOcx();
        int sep=user.IndexOf('\\');
        if(sep>0 && sep<user.Length-1) {
            Set(c,"Domain",user.Substring(0,sep));
            Set(c,"UserName",user.Substring(sep+1));
        } else {
            Set(c,"UserName",user);
        }
        Set(Read("AdvancedSettings7"),"ClearTextPassword",password ?? "");
    }
    internal void Connect() { Invoke(GetOcx(),"Connect",BindingFlags.InvokeMethod); }
    internal void Disconnect() { if(ConnectionState!=0) Invoke(GetOcx(),"Disconnect",BindingFlags.InvokeMethod); }
}

internal static class Entry {
    internal static readonly string LogDir=AppDomain.CurrentDomain.BaseDirectory;
    internal static readonly string Root=Path.GetFullPath(Path.Combine(LogDir,"..",".."));
    internal static readonly string Python=Path.Combine(Root,@".venv\Scripts\python.exe");
    internal const string Wake=@"Local\OneDragon.DesktopSession.Show";
    internal const int MinWidth=640, MaxWidth=7680, MinHeight=480, MaxHeight=4320;
    internal static int Width=1920, Height=1080;
    internal static bool KeepStartup;
    internal static bool AutoLogin;
    static void ParseOptions(string[] args) {
        int width=1920, height=1080;
        for(int i=0;i<args.Length;i++) {
            if(args[i]=="--width" && i+1<args.Length) { if(!int.TryParse(args[++i],out width)) width=0; }
            else if(args[i]=="--height" && i+1<args.Length) { if(!int.TryParse(args[++i],out height)) height=0; }
            else if(args[i]=="--keep-startup") KeepStartup=true;
            else if(args[i]=="--auto-login") AutoLogin=true;
        }
        if(width<MinWidth || width>MaxWidth || height<MinHeight || height>MaxHeight)
            throw new Exception("分辨率需在 "+MinWidth+" × "+MinHeight+" 至 "+MaxWidth+" × "+MaxHeight+" 之间。");
        Width=width; Height=height;
    }
    static string OptionsLine() {
        return "--width "+Width+" --height "+Height+(KeepStartup ? " --keep-startup" : "")
            +(AutoLogin ? " --auto-login" : "");
    }
    internal static void Log(string msg) {
        try {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(Path.Combine(LogDir,"session.log"),DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")+"  ["+Native.Self+"] "+msg+Environment.NewLine,Encoding.UTF8);
        } catch {}
    }
    internal static string Report(string token) { return Path.Combine(LogDir,token+".txt"); }
    internal static void Dispatch(int id, string token) {
        if(id<=0 || Native.Child()!=id || !Native.ShellReady(id)) throw new Exception("未找到本次分身，已取消启动。");
        string account=WindowsIdentity.GetCurrent().Name;
        dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
        service.Connect();
        dynamic root=service.GetFolder(@"\");
        dynamic def=service.NewTask(0);
        def.Principal.UserId=account;
        def.Principal.LogonType=3;
        def.Principal.RunLevel=Native.Admin ? 1 : 0;
        def.Settings.AllowDemandStart=true;
        def.Settings.DisallowStartIfOnBatteries=false;
        def.Settings.StopIfGoingOnBatteries=false;
        def.Settings.ExecutionTimeLimit="PT0S";
        dynamic action=def.Actions.Create(0);
        action.Path=Application.ExecutablePath;
        action.WorkingDirectory=Root;
        action.Arguments="--inside "+id+" "+token;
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
        if(args.Length>0 && args[0]=="--inside") return Inside(args);
        if(args.Length>0 && args[0]=="--restore-guard") {
            try { LogonGuard.Recover(); }
            catch(Exception ex) { Log("兜底恢复开机自启项失败："+ex.GetBaseException().Message); }
            return 0;
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try {
            if(!File.Exists(Python) || !File.Exists(Path.Combine(Root,@"src\zzz_od\gui\app.py")))
                throw new Exception("未找到当前一条龙的虚拟环境或 GUI 入口。请先运行官方启动器完成安装。");
            if(Native.Self!=Native.WTSGetActiveConsoleSessionId()) throw new Exception("请在本机主桌面运行。");
            ParseOptions(args);
            if(!Native.Admin) {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath){
                    Verb="runas",UseShellExecute=true,Arguments=OptionsLine()
                });
                return 0;
            }
            bool first;
            using(var show=new EventWaitHandle(false,EventResetMode.AutoReset,Wake,out first)) {
                if(!first) { show.Set(); return 0; }
                LogonGuard.Recover();
                if(Native.Child()>0) throw new Exception("已有子会话，请先检查 BetterGI 或其他分身。不会接管现有会话。");
                CheckGame(-1);
                bool enabled;
                if(!Native.WTSIsChildSessionsEnabled(out enabled) || (!enabled && !Native.WTSEnableChildSessions(true)))
                    throw new Exception("无法启用 Windows 子会话。请确认系统版本支持桌面分身。");
                Application.Run(new Dashboard(show));
            }
            return 0;
        } catch(Exception e) {
            Log(e.GetBaseException().Message);
            MessageBox.Show(e.GetBaseException().Message,"一条龙 · 桌面分身");
            return 1;
        }
    }
}
