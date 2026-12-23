using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

internal sealed class Dashboard : Form {
    readonly DesktopHost host = new DesktopHost();
    readonly Label status = new Label();
    readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer {Interval=400};
    readonly FlowLayoutPanel bar = new FlowLayoutPanel();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly EventWaitHandle wake;
    readonly Button retry, gui;
    readonly Size largeSize, smallSize;
    bool loggedIn, closed, parked, maximized, reconnecting, usedSavedCredential;
    Rectangle previous;
    int child=-1;
    string pending;
    DateTime deadline, guardDeadline=DateTime.MinValue;

    internal Dashboard(EventWaitHandle show) {
        wake=show;
        Text="桌面分身  ·  绝区零一条龙";
        StartPosition=FormStartPosition.CenterScreen;
        Font=new Font("Microsoft YaHei UI",10);
        BackColor=Color.FromArgb(21,27,38);
        ForeColor=Color.White;
        AutoScaleMode=AutoScaleMode.None;
        try { Icon=new Icon(Path.Combine(Entry.Root,@"assets\ui\logo.ico")); } catch {}
        double ratio=(double)Entry.Width/Math.Max(1,Entry.Height);
        Rectangle work=Screen.PrimaryScreen.WorkingArea;
        int largeW=Math.Max(720,Math.Min(1360,(int)(work.Width*.86)));
        int maxViewH=Math.Max(180,work.Height-80-94);
        int largeViewH=Math.Min(maxViewH,Math.Max(180,(int)Math.Round(largeW/ratio)));
        int smallW=720;
        int smallViewH=Math.Min(maxViewH,Math.Max(180,(int)Math.Round(smallW/ratio)));
        largeSize=new Size(largeW,largeViewH+94);
        smallSize=new Size(smallW,smallViewH+94);
        ClientSize=largeSize;
        MinimumSize=new Size(720,Math.Min(420,smallSize.Height));
        bar.Dock=DockStyle.Top; bar.Height=54; bar.Padding=new Padding(8,6,0,0);
        retry=Add("重新连接",Connect,true);
        retry.Visible=false;
        gui=Add("打开一条龙",Launch,false);
        gui.Enabled=false;
        Add("小窗 / 还原",delegate {
            WindowState=FormWindowState.Normal;
            ClientSize=ClientSize.Width>smallSize.Width+8 ? smallSize : largeSize;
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
        tray.Text="桌面分身 · 双击显示";
        tray.DoubleClick+=delegate {RestoreHost();};
        tray.ContextMenuStrip=new ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("显示分身",null,delegate {RestoreHost();});
        tray.ContextMenuStrip.Items.Add("关闭分身…",null,delegate {RestoreHost(); Close();});
        host.LoggedIn+=delegate {
            loggedIn=true;
            Entry.Log(usedSavedCredential ? "RDP 使用已保存密码登录完成" : "RDP 登录完成");
        };
        host.Dropped+=delegate(int reason) {
            if(closed) return;
            bool wasLoggedIn=loggedIn;
            if(usedSavedCredential && !wasLoggedIn) {
                // 不重试已失效的密码，避免反复失败触发账户锁定；下次在主界面重新填写。
                CredentialStore.Delete();
                usedSavedCredential=false;
                LogonGuard.Release("自动登录失败");
                guardDeadline=DateTime.MinValue;
                loggedIn=false; gui.Enabled=false;
                if(parked) BeginInvoke(new Action(RestoreHost));
                retry.Visible=false;
                Say("自动登录失败 ("+reason+")。已清除保存的密码，请关闭分身窗口后在主界面重新连接并填写密码。");
                return;
            }
            LogonGuard.Release("连接已断开");
            guardDeadline=DateTime.MinValue;
            loggedIn=false; gui.Enabled=false;
            if(parked) BeginInvoke(new Action(RestoreHost));
            retry.Visible=child<0;
            string guide;
            if(child>=0) guide="请检查会话状态后关闭分身。";
            else if(Entry.AutoLogin && !usedSavedCredential && !wasLoggedIn)
                guide="自动登录未成功；请关闭分身窗口，在主界面重新连接时填写 Windows 密码（PIN 不可用于分身）。";
            else guide="准备好 Windows 密码后点击「重新连接」。";
            Say("连接已断开 ("+reason+")。"+guide);
        };
        Shown+=delegate {
            try {
                host.Configure(Entry.Width,Entry.Height);
                poll.Tick+=Tick;
                poll.Start();
                Connect();
            } catch(Exception ex) { Say("无法初始化远程桌面："+ex.GetBaseException().Message); }
        };
        FormClosing+=ClosingSession;
        FormClosed+=delegate {LogonGuard.Release("窗口已关闭"); tray.Dispose(); poll.Dispose();};
    }
    void Connect() {
        bool armed=false;
        try {
            if(child>0 || loggedIn || host.ConnectionState!=0) return;
            if(Native.Child()>0) { retry.Visible=true; Say("检测到已有子会话。若刚断开，请稍等再试。"); return; }
            usedSavedCredential=false;
            if(Entry.AutoLogin) {
                string savedUser, savedPassword;
                if(CredentialStore.Load(out savedUser, out savedPassword)) {
                    try {
                        host.SetCredentials(savedUser,savedPassword);
                        usedSavedCredential=true;
                    } catch(Exception ex) {
                        Entry.Log("应用已保存的自动登录凭据失败："+ex.GetBaseException().Message);
                    }
                }
            }
            if(!Entry.KeepStartup) {
                // 必须在 Windows 开始子会话登录前暂停，登录进程才读不到自启项。
                Say("正在暂停本次登录的开机自启项…");
                LogonGuard.Arm();
                armed=true;
            }
            Say(usedSavedCredential ? "正在使用已保存的密码登录分身…" : "正在连接本机  ·  请在 Windows 登录界面输入当前账户的密码。");
            retry.Visible=false;
            host.Connect();
            guardDeadline=LogonGuard.IsActive ? DateTime.UtcNow.AddSeconds(300) : DateTime.MinValue;
        } catch(Exception ex) {
            if(armed) LogonGuard.Release("连接失败");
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
        Entry.Log("后台运行  visible="+host.Visible+" iconic="+Native.IsIconic(Handle)+" bounds="+Bounds);
    }
    void RestoreHost() {
        if(closed) return;
        if(parked) {
            parked=false;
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
    void Say(string text) { status.Text=text; Entry.Log(text); }
    void Tick(object sender,EventArgs e) {
        if(closed) return;
        try {
            if(wake.WaitOne(0)) RestoreHost();
            if(parked && (Native.GetForegroundWindow()==Handle || SystemInformation.VirtualScreen.IntersectsWith(Bounds))) RestoreHost();
            if(LogonGuard.IsActive && guardDeadline!=DateTime.MinValue && DateTime.UtcNow>guardDeadline) {
                // 尚未登录成功：子会话启动项还没运行，直接全部恢复。
                LogonGuard.Release("等待登录超时");
                guardDeadline=DateTime.MinValue;
            }
            LogonGuard.Tick();
            if(!loggedIn || host.ConnectionState!=1) return;
            if(child<0) {
                int id=Native.Child();
                if(id<=0 || !Native.ShellReady(id)) return;
                child=id;
                Say("已连接分身 "+id+"  ·  "+Entry.Width+" × "+Entry.Height);
                guardDeadline=DateTime.MinValue;
                LogonGuard.OnChildReady();
                Launch();
            }
            if(pending==null) return;
            string file=Entry.Report(pending);
            if(File.Exists(file)) {
                string msg;
                try {msg=File.ReadAllText(file);} catch(IOException) {return;}
                if(msg.Length==0) return;
                try {File.Delete(file);}catch{}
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
        LogonGuard.Release("关闭分身");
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
