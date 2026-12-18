using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

internal sealed class Dashboard : Form {
    BackgroundAudio audio;
    readonly DesktopHost host = new DesktopHost();
    readonly Label status = new Label();
    readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer {Interval=400};
    readonly FlowLayoutPanel bar = new FlowLayoutPanel();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly EventWaitHandle wake;
    readonly Button retry, gui;
    readonly bool clean;
    bool launched, compact;
    DateTime signedIn, shellDeadline, nextCheck;
    bool requestedShell;
    System.Diagnostics.Process listener;
    DateTime nextSound;
    bool loggedIn, closed, parked, maximized, reconnecting;
    Rectangle previous;
    int child=-1;
    string pending;
    DateTime deadline;

    internal Dashboard(EventWaitHandle show,bool cleanMode) {
        clean=cleanMode;
        wake=show;
        Text="桌面分身  ·  绝区零一条龙";
        StartPosition=FormStartPosition.CenterScreen;
        Font=new Font("Microsoft YaHei UI",10);
        BackColor=Color.FromArgb(21,27,38);
        ForeColor=Color.White;
        AutoScaleMode=AutoScaleMode.None;
        try { Icon=new Icon(Path.Combine(Entry.Root,@"assets\ui\logo.ico")); } catch {}
        int w=Math.Min(1200,(int)(Screen.PrimaryScreen.WorkingArea.Width*.86));
        int h=Math.Min(w*9/16+94,Screen.PrimaryScreen.WorkingArea.Height-80);
        ClientSize=new Size(w,h);
        MinimumSize=new Size(720,460);
        bar.Dock=DockStyle.Top; bar.Height=54; bar.Padding=new Padding(8,6,0,0);
        retry=Add("重新连接",Connect,true);
        retry.Visible=false;
        gui=Add("打开一条龙",Launch,false);
        gui.Enabled=false;
        Add("小窗 / 还原",delegate {
            WindowState=FormWindowState.Normal;
            ClientSize=ClientSize.Width>760 ? new Size(720,499):new Size(w,h);
        },false);
        Add("后台运行",Park,true);
        Add("关闭分身",delegate {Close();},false);
        status.Dock=DockStyle.Bottom; status.Height=40; status.Padding=new Padding(12,0,0,0);
        status.TextAlign=ContentAlignment.MiddleLeft;
        status.ForeColor=Color.FromArgb(193,218,255);
        Panel view=new Panel {Dock=DockStyle.Fill,BackColor=Color.Black};
        Controls.Add(view); Controls.Add(bar); Controls.Add(status);
        view.Controls.Add(host);
        tray.Icon=Icon;
        tray.Text="桌面分身 · 后台自动静音 · 双击显示";
        tray.DoubleClick+=delegate {RestoreHost();};
        tray.ContextMenuStrip=new ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("显示分身",null,delegate {RestoreHost();});
        tray.ContextMenuStrip.Items.Add("关闭分身…",null,delegate {RestoreHost(); Close();});
        host.LoggedIn+=delegate { loggedIn=true; signedIn=DateTime.UtcNow; Entry.Log("RDP 登录完成"); };
        host.Dropped+=delegate(int reason) {
            if(closed) return;
            loggedIn=false; gui.Enabled=false;
            if(parked) BeginInvoke(new Action(RestoreHost));
            retry.Visible=child<0;
            Say("连接已断开 ("+reason+")。"+(child<0?"准备好 Windows 密码后点击「重新连接」。":"请检查会话状态后关闭分身。"));
        };
        Shown+=delegate {
            try {
                try {
                    audio=new BackgroundAudio(System.Diagnostics.Process.GetCurrentProcess().Id,Handle,Entry.Log);
                } catch(Exception ex) {
                    Entry.Log("无法启动分身静音监控："+ex.GetType().Name);
                }
                host.Configure(clean);
                poll.Tick+=Tick;
                poll.Start();
                Connect();
            } catch(Exception ex) { Say("无法初始化远程桌面："+ex.GetBaseException().Message); }
        };
        FormClosing+=ClosingSession;
        FormClosed+=delegate {
            if(audio!=null) audio.Dispose();
            if(listener!=null)listener.Dispose();
            tray.Dispose(); poll.Dispose();
        };
    }
    void Connect() {
        try {
            if(child>0 || loggedIn || host.ConnectionState!=0) return;
            if(Native.Child()>0) { retry.Visible=true; Say("检测到已有子会话。若刚断开，请稍等再试。"); return; }
            Say("正在连接本机  ·  请在 Windows 登录界面输入当前账户的密码。");
            retry.Visible=false;
            host.Connect();
        } catch(Exception ex) {
            retry.Visible=true; Say("连接失败："+ex.GetBaseException().Message);
        }
    }
    Button Add(string label,Action action,bool primary) {
        var b=new Button {Text=label,FlatStyle=FlatStyle.Flat, Size=new Size(121,36),
            ForeColor=Color.White,BackColor=primary?Color.FromArgb(34,105,211):Color.FromArgb(49,61,80)};
        b.FlatAppearance.BorderSize=0;
        b.Click+=delegate {action();};
        bar.Controls.Add(b);
        return b;
    }

    // Windows 原生最小化可能挂起 RDP 输入。保持 ActiveX 可见和原有尺寸，
    // 将整个窗口移到虚拟屏幕之外，并由托盘、任务栏或主程序唤回。
    protected override void WndProc(ref Message msg) {
        if(!closed && msg.Msg==0x112 && (msg.WParam.ToInt64() & 0xfff0)==0xf020) {
            Park(); return;
        }
        base.WndProc(ref msg);
    }
    protected override void OnResize(EventArgs e) {
        base.OnResize(e);
        if(!closed && IsHandleCreated && WindowState==FormWindowState.Minimized && !reconnecting) {
            reconnecting=true;
            BeginInvoke(new Action(delegate {
                if(!closed) { WindowState=FormWindowState.Normal; Park(); }
                reconnecting=false;
            }));
        }
    }
    protected override void OnActivated(EventArgs e) {
        base.OnActivated(e);
        if(parked && !closed && !reconnecting) BeginInvoke(new Action(RestoreHost));
    }
    void Park() {
        if(closed) return;
        if(!parked) {
            maximized=WindowState==FormWindowState.Maximized;
            WindowState=FormWindowState.Normal;
            previous=Bounds;
        }
        var area=SystemInformation.VirtualScreen;
        tray.Visible=true;
        Native.SetWindowPos(Handle,new IntPtr(1),area.Left-Width-64,area.Top,0,0,0x11);
        if(area.IntersectsWith(Bounds) || Native.IsIconic(Handle)) {
            RestoreHost(); Say("后台切换失败，已还原窗口。"); return;
        }
        if(Native.GetForegroundWindow()==Handle) Native.SetForegroundWindow(Native.GetShellWindow());
        parked=true;
        if(audio!=null) audio.Parked=true;
        Entry.Log("后台运行  visible="+host.Visible+" iconic="+Native.IsIconic(Handle)+" bounds="+Bounds);
    }
    void RestoreHost() {
        if(closed) return;
        if(parked) {
            parked=false;
            if(audio!=null) audio.Parked=false;
            var screen=Screen.FromRectangle(previous).WorkingArea;
            if(!screen.IntersectsWith(previous)) previous.Location=screen.Location;
            Bounds=previous;
            if(maximized) WindowState=FormWindowState.Maximized;
            tray.Visible=false;
            Entry.Log("已显示分身");
        }
        Native.SetForegroundWindow(Handle);
        host.Focus();
    }
    void Say(string text) {
        string prefix=(clean && launched && !compact) ? "未启用精简桌面，可能重复自启  ·  " : "";
        status.Text=prefix+text; Entry.Log(status.Text);
    }
    void ShellStatus(bool isolated) {
        compact=isolated;
        string mode=compact ? "精简桌面" : clean ? "系统未采用精简桌面，可能重复自启" : "普通桌面";
        Text="桌面分身  ·  绝区零一条龙  ·  "+mode;
        Entry.Log("分身 "+child+"  ·  "+mode);
    }
    void Tick(object sender,EventArgs e) {
        if(closed) return;
        try {
            if(wake.WaitOne(0)) RestoreHost();
            if(parked && (Native.GetForegroundWindow()==Handle || SystemInformation.VirtualScreen.IntersectsWith(Bounds))) RestoreHost();
            if(!loggedIn || host.ConnectionState!=1) return;
            if(child<0) {
                int id=Native.Child();
                if(id<=0) return;
                child=id;
                Say("已连接分身 "+id+"  ·  正在确认桌面模式…");
            }
            if(!launched) {
                bool regular=Native.InSession("explorer",child);
                bool workspace=clean && Native.HasWorkspace(child);
                if(!regular && !workspace) {
                    if((DateTime.UtcNow-signedIn).TotalSeconds>25 && !status.Text.Contains("未能启动"))
                        Say("未能启动桌面。请关闭分身，重新连接时取消勾选「精简桌面」。");
                    return;
                }
                if(clean && regular && !requestedShell && !workspace && (DateTime.UtcNow-signedIn).TotalSeconds<10) {
                    requestedShell=true;
                    shellDeadline=DateTime.UtcNow.AddSeconds(11);
                    Say("正在切换至精简桌面…");
                    try { Entry.Dispatch(child,Guid.NewGuid().ToString("N"),true); }
                    catch(Exception ex) {
                        Entry.Log("精简桌面启动失败 "+ex.GetType().Name);
                        shellDeadline=DateTime.UtcNow;
                    }
                    return;
                }
                if(requestedShell && regular && DateTime.UtcNow<shellDeadline) return;
                launched=true;
                ShellStatus(workspace && !regular);
                Launch();
            }
            if(compact && DateTime.UtcNow>=nextCheck) {
                nextCheck=DateTime.UtcNow.AddSeconds(3);
                if(Native.InSession("explorer",child)) {
                    ShellStatus(false);
                    Say("检测到常规桌面进程。");
                }
            }
            if(DateTime.UtcNow>=nextSound) {
                nextSound=DateTime.UtcNow.AddSeconds(5);
                if((listener==null || listener.HasExited) && Native.InSession("ZenlessZoneZero",child)) {
                    if(listener!=null)listener.Dispose();
                    listener=null;
                    try {
                        listener=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                            Application.ExecutablePath,"--listen "+child+" "+System.Diagnostics.Process.GetCurrentProcess().Id) {
                                UseShellExecute=false,CreateNoWindow=true
                            });
                    } catch(Exception ex) { Entry.Log("无法启动游戏声音 "+ex.GetType().Name); }
                }
            }
            if(pending==null) return;
            string file=Entry.Report(pending);
            if(File.Exists(file)) {
                string msg;
                try {msg=File.ReadAllText(file);} catch(IOException) {return;}
                if(msg.Length==0) return;
                try {File.Delete(file);}catch{}
                if(compact && Native.InSession("explorer",child)) ShellStatus(false);
                Say(msg);
            } else if(DateTime.UtcNow>deadline) {
                Say("未收到界面就绪回执。请先在分身内检查一条龙是否已打开。");
            } else return;
            pending=null; gui.Enabled=true;
        } catch(Exception ex) { Say(ex.GetBaseException().Message); }
    }
    void Launch() {
        if(pending!=null || child<=0 || !loggedIn) return;
        try {
            gui.Enabled=false;
            string token=Guid.NewGuid().ToString("N");
            Entry.Dispatch(child,token);
            pending=token;
            deadline=DateTime.UtcNow.AddSeconds(90);
            Say("正在分身中打开一条龙，请稍候…");
        } catch(Exception ex) { Say("启动失败："+ex.GetBaseException().Message); gui.Enabled=true; }
    }
    void ClosingSession(object sender, FormClosingEventArgs e) {
        if(closed) return;
        if(parked) RestoreHost();
        bool canEnd=child>0 && child==Native.Child();
        if(canEnd && MessageBox.Show(this,
            "注销分身将结束其中的游戏和所有程序，未保存内容会丢失。\n确认已结束任务并关闭分身？",
            "关闭桌面分身",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) {
            e.Cancel=true; return;
        }
        closed=true; poll.Stop();
        if(canEnd && Native.Child()==child) {
            if(!Native.WTSLogoffSession(IntPtr.Zero,child,false)) {
                Say("无法注销本次分身，请在分身内手动注销。");
                closed=false; e.Cancel=true; poll.Start(); return;
            }
            Entry.Log("已请求注销本次分身 "+child);
        }
        try{host.Disconnect();}catch{}
    }
}
