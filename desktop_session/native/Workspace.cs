using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// 作为 RDP 的初始程序留在分身中。只提供窗口切换，不执行 Run 项和启动文件夹。
internal sealed class Workspace : Form {
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr hwnd,int command);
    readonly Label hint=new Label();

    internal static string StartProgram(string path) {
        if(!Path.IsPathRooted(path) || path.IndexOfAny(new[]{'"','\r','\n'})!=-1)
            throw new ArgumentException("精简桌面路径无效。");
        string result=path.Contains(" ") ? "\""+path+"\"" : path;
        if(result.Length>=260) throw new ArgumentException("安装路径过长，无法使用精简桌面。");
        return result;
    }
    internal static bool IsRemoteShell(int count,int id,uint console,bool remote) {
        return count==0 && remote && id>0 && id!=console;
    }
    internal static bool CanSwitch(int session,int self,string process,string title) {
        if(session<=0 || session!=self) return false;
        return process=="ZenlessZoneZero" ||
            ((process=="python" || process=="pythonw") && title.Contains("一条龙"));
    }

    internal Workspace() {
        Text="一条龙 · 精简桌面";
        FormBorderStyle=FormBorderStyle.None;
        ShowInTaskbar=false;
        StartPosition=FormStartPosition.Manual;
        Bounds=Screen.PrimaryScreen.Bounds;
        BackColor=Color.FromArgb(18,25,38);
        ForeColor=Color.White;
        Font=new Font("Microsoft YaHei UI",12);
        var panel=new Panel{Size=new Size(640,220),Anchor=AnchorStyles.None};
        var title=new Label{Dock=DockStyle.Top,Height=60,Text="一条龙  ·  精简桌面",
            TextAlign=ContentAlignment.MiddleCenter,Font=new Font(Font.FontFamily,22,FontStyle.Bold)};
        hint.Dock=DockStyle.Bottom; hint.Height=70;
        hint.TextAlign=ContentAlignment.MiddleCenter;
        hint.ForeColor=Color.FromArgb(183,207,241);
        hint.Text="分身正在打开一条龙。需要重新启动时，请点顶部「打开一条龙」。";
        panel.Controls.Add(title); panel.Controls.Add(hint);
        panel.Controls.Add(SwitchButton("返回一条龙",116,false));
        panel.Controls.Add(SwitchButton("返回游戏",332,true));
        Controls.Add(panel);
        Shown+=delegate {panel.Location=new Point((ClientSize.Width-panel.Width)/2,(ClientSize.Height-panel.Height)/2);};
        FormClosing+=delegate(object sender,FormClosingEventArgs e) {
            if(e.CloseReason==CloseReason.UserClosing) {
                e.Cancel=true;
                hint.Text="请保存进度后，点击分身顶部的「关闭分身」。";
            }
        };
    }
    Button SwitchButton(string caption,int x,bool game) {
        var button=new Button{Text=caption,Size=new Size(192,52),Location=new Point(x,81),
            FlatStyle=FlatStyle.Flat,BackColor=game?Color.FromArgb(36,100,205):Color.FromArgb(57,76,103)};
        button.FlatAppearance.BorderSize=0;
        button.Click+=delegate {
            foreach(string name in game ? new[]{"ZenlessZoneZero"} : new[]{"python","pythonw"}) {
                foreach(Process p in Process.GetProcessesByName(name)) using(p) {
                    try {
                        if(p.SessionId!=Native.Self || !CanSwitch(p.SessionId,Native.Self,name,p.MainWindowTitle)) continue;
                        IntPtr window=p.MainWindowHandle;
                        if(window==IntPtr.Zero) continue;
                        if(Native.IsIconic(window)) ShowWindowAsync(window,9);
                        Native.SetForegroundWindow(window);
                        return;
                    } catch(InvalidOperationException) {} catch(System.ComponentModel.Win32Exception) {}
                }
            }
            hint.Text=game ? "未找到游戏窗口，请先在分身里启动游戏。" : "未找到一条龙窗口，请点击顶部「打开一条龙」。";
        };
        return button;
    }
}
