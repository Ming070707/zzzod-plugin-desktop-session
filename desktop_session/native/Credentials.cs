using System;
using System.Runtime.InteropServices;
using System.Text;

// 读取/清除由插件界面写入 Windows 凭据管理器的自动登录密码。
// 插件只在本机当前用户下保存一条通用凭据，日志与配置不记录密码。
internal static class CredentialStore {
    const int CredTypeGeneric = 1;
    const int ErrorNotFound = 1168;
    const string Target = "zzzod/desktop-session/localhost";

    [StructLayout(LayoutKind.Sequential)]
    struct NativeCredential {
        public int Flags;
        public int Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredRead(string target, int type, int flags, out IntPtr credential);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern void CredFree(IntPtr buffer);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDelete(string target, int type, int flags);

    internal static bool Load(out string user, out string password) {
        user = null;
        password = null;
        IntPtr ptr;
        if(!CredRead(Target, CredTypeGeneric, 0, out ptr)) {
            int error = Marshal.GetLastWin32Error();
            if(error != ErrorNotFound) Entry.Log("读取自动登录凭据失败，错误码 " + error);
            return false;
        }
        try {
            NativeCredential cred = (NativeCredential)Marshal.PtrToStructure(ptr, typeof(NativeCredential));
            if(cred.UserName == IntPtr.Zero || cred.CredentialBlob == IntPtr.Zero) return false;
            string name = Marshal.PtrToStringUni(cred.UserName);
            if(string.IsNullOrEmpty(name)) return false;
            byte[] data = new byte[Math.Max(0, cred.CredentialBlobSize)];
            if(data.Length > 0) Marshal.Copy(cred.CredentialBlob, data, 0, data.Length);
            user = name;
            password = Encoding.Unicode.GetString(data);
            return true;
        } catch(Exception ex) {
            Entry.Log("解析自动登录凭据失败：" + ex.GetBaseException().Message);
            return false;
        } finally {
            CredFree(ptr);
        }
    }

    internal static void Delete() {
        if(CredDelete(Target, CredTypeGeneric, 0)) return;
        int error = Marshal.GetLastWin32Error();
        if(error != ErrorNotFound) Entry.Log("清除自动登录凭据失败，错误码 " + error);
    }
}
