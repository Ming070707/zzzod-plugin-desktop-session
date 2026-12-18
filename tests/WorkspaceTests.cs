using System;
using System.Windows.Forms;

internal sealed class WorkspaceTests : Form {
    protected override bool ShowWithoutActivation {get {return true;}}
    static void Check(bool result) {if(!result) throw new Exception("Unexpected workspace state");}

    static void VerifyControl(bool clean) {
        using(var form=new WorkspaceTests()) {
            form.ShowInTaskbar=false;
            form.Opacity=0;
            var host=new DesktopHost();
            form.Controls.Add(host);
            form.Show();
            host.Configure(clean);
            Check(host.ConnectionState==0 && host.AudioQuality==2);
            Check(host.InitialProgram==(clean?Workspace.StartProgram(Application.ExecutablePath):""));
            Console.WriteLine("RDP configuration OK. clean="+clean+" disconnected=true");
            form.Close();
        }
    }
    [STAThread] static void Main() {
        Check(!Workspace.IsRemoteShell(0,1,1,false));
        Check(!Workspace.IsRemoteShell(0,1,1,true));
        Check(!Workspace.IsRemoteShell(3,4,1,true));
        Check(Workspace.IsRemoteShell(0,4,1,true));
        Check(Workspace.StartProgram(@"D:\Folder with spaces\Demo.exe")=="\"D:\\Folder with spaces\\Demo.exe\"");
        Check(Workspace.StartProgram(@"D:\Folder\Demo.exe")==@"D:\Folder\Demo.exe");
        Check(!Workspace.CanSwitch(1,4,"ZenlessZoneZero","绝区零"));
        Check(!Workspace.CanSwitch(4,4,"explorer","一条龙"));
        Check(Workspace.CanSwitch(4,4,"python","绝区零 一条龙"));
        Check(Workspace.CanSwitch(4,4,"ZenlessZoneZero","绝区零"));
        Check(!Native.InSession("explorer",Native.Self));
        Check(Workspace.CanRetire(4,1,true,4,1.5));
        Check(!Workspace.CanRetire(4,1,true,1,1.5));
        Check(!Workspace.CanRetire(1,1,true,1,1.5));
        Check(!Workspace.CanRetire(4,1,false,4,1.5));
        Check(!Workspace.CanRetire(4,uint.MaxValue,true,4,1.5));
        Check(!Workspace.CanRetire(4,1,true,4,12));
        Check(!Workspace.CanRetire(4,1,true,4,-1));
        Application.EnableVisualStyles();
        VerifyControl(true);
        VerifyControl(false);
    }
}
