using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;

// Windows 会在每次登录（包括桌面分身的子会话登录）时重新运行当前用户的开机自启项。
// 连接前临时暂停常见自启渠道；子会话界面就绪后按日志原样分阶段恢复，主桌面不受影响。
internal static class LogonGuard {
    const string PolicyKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    const string ShellFolders = @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";
    const string UwpPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    const int TriggerLogon = 9;
    const int TriggerTime = 1;
    const int SettingsGraceSeconds = 20;
    const int LoginWaitSeconds = 300;
    const double MaxTaskDelaySeconds = 86400;
    const string BackupTaskName = "ZZZ-OneDragon-Session-Guard-Restore";

    static readonly object Sync = new object();
    static readonly string JournalPath = Path.Combine(Entry.LogDir, "startup-guard.xml");
    static readonly string EmptyDir = Path.Combine(Entry.LogDir, "startup-empty");
    static readonly List<RegItem> armedRegs = new List<RegItem>();
    static readonly List<UwpItem> armedUwp = new List<UwpItem>();
    static readonly List<TaskItem> armedTasks = new List<TaskItem>();
    static volatile bool active;
    static bool childReady, settingsRestored;
    static DateTime settingsDueAt;

    internal static bool IsActive { get { return active; } }

    sealed class RegItem {
        internal string Hive, Key, Name, Data;
        internal bool Existed, KeyExisted;
        internal RegistryValueKind Kind;
        internal object NewValue;
        internal RegistryValueKind NewKind;
    }
    sealed class UwpItem { internal string Package, Task; internal int State; }
    sealed class TaskItem {
        internal string Path;
        internal double DelaySeconds;
        internal bool Restored;
        internal DateTime ReleaseAt;
    }

    internal static void Arm() {
        lock(Sync) {
            if(active) return;
            if(File.Exists(JournalPath)) RestoreJournal("上次未完成的恢复");
            try {
                Directory.CreateDirectory(Entry.LogDir);
                Directory.CreateDirectory(EmptyDir);
                var regs = new List<RegItem>();
                PlanReg(regs, "HKCU", PolicyKey, "DisableCurrentUserRun", 1, RegistryValueKind.DWord);
                PlanReg(regs, "HKCU", PolicyKey, "DisableCurrentUserRunOnce", 1, RegistryValueKind.DWord);
                PlanReg(regs, "HKLM", PolicyKey, "DisableLocalMachineRun", 1, RegistryValueKind.DWord);
                PlanReg(regs, "HKLM", PolicyKey, "DisableLocalMachineRunOnce", 1, RegistryValueKind.DWord);
                PlanReg(regs, "HKCU", ShellFolders, "Startup", EmptyDir, RegistryValueKind.ExpandString);
                PlanReg(regs, "HKLM", ShellFolders, "Common Startup", EmptyDir, RegistryValueKind.ExpandString);
                var uwp = new List<UwpItem>();
                ScanUwp(uwp);
                var tasks = new List<TaskItem>();
                try { ScanTasks(tasks); }
                catch(Exception ex) { Entry.Log("扫描登录计划任务失败：" + ex.GetBaseException().Message); tasks.Clear(); }

                // 先写恢复记录，再修改系统设置；即使中途崩溃，下次启动也能恢复。
                WriteJournal(regs, uwp, tasks);
                try {
                    foreach(RegItem r in regs) ApplyReg(r);
                    foreach(UwpItem u in uwp) {
                        try { SetUwpState(u.Package, u.Task, u.State == 4 ? 3 : 1); }
                        catch(Exception ex) { Entry.Log("暂停 UWP 自启项失败 " + u.Package + "/" + u.Task + " " + ex.Message); }
                    }
                    if(tasks.Count > 0) SetTasksEnabled(tasks, false);
                    double maxDelay = 0;
                    foreach(TaskItem t in tasks) if(t.DelaySeconds > maxDelay) maxDelay = t.DelaySeconds;
                    // 备用任务：宿主异常退出或被杀时，仍能由任务计划程序自动恢复原设置。
                    ScheduleBackup(maxDelay);
                } catch {
                    RestoreJournal("暂停自启项失败");
                    throw;
                }
                armedRegs.Clear(); armedRegs.AddRange(regs);
                armedUwp.Clear(); armedUwp.AddRange(uwp);
                armedTasks.Clear(); armedTasks.AddRange(tasks);
                childReady = false; settingsRestored = false; settingsDueAt = DateTime.MinValue;
                active = true;
                Entry.Log("已暂停开机自启项：策略与文件夹 " + regs.Count + " 项，UWP " + uwp.Count
                    + " 项，登录计划任务 " + tasks.Count + " 项");
            } catch(Exception ex) {
                Entry.Log("暂停开机自启项失败：" + ex.GetBaseException().Message);
                throw new Exception("无法暂时暂停开机自启项，已取消连接：" + ex.GetBaseException().Message);
            }
        }
    }

    // 子会话的 explorer 已就绪：立刻恢复注册表与启动文件夹，登录计划任务按其延迟到期后再恢复。
    internal static void OnChildReady() {
        lock(Sync) {
            if(!active || childReady) return;
            childReady = true;
            DateTime now = DateTime.UtcNow;
            settingsDueAt = now.AddSeconds(SettingsGraceSeconds);
            settingsRestored = false;
            foreach(TaskItem task in armedTasks) {
                double delay = Math.Max(0, Math.Min(MaxTaskDelaySeconds, task.DelaySeconds));
                task.Restored = false;
                task.ReleaseAt = now.AddSeconds(SettingsGraceSeconds + delay);
            }
            Entry.Log("子会话已就绪，将在 " + SettingsGraceSeconds + " 秒后恢复常规自启设置，延迟计划任务逐个恢复");
        }
    }

    // 由界面定时器轮询，负责到期的分阶段恢复。
    internal static void Tick() {
        lock(Sync) {
            if(!active || !childReady) return;
            DateTime now = DateTime.UtcNow;
            try {
                if(!settingsRestored && now >= settingsDueAt) {
                    int failed = RestoreSettings(armedRegs, armedUwp, "分身就绪");
                    settingsRestored = true;
                    Entry.Log("已恢复注册表与启动文件夹自启设置" + (failed > 0 ? "，失败 " + failed + " 项" : ""));
                }
                var due = new List<TaskItem>();
                foreach(TaskItem task in armedTasks)
                    if(!task.Restored && now >= task.ReleaseAt) due.Add(task);
                if(due.Count > 0) RestoreTaskItems(due, true);
            } catch(Exception ex) {
                Entry.Log("分阶段恢复开机自启项失败：" + ex.GetBaseException().Message);
            }
        }
    }

    internal static void Release(string reason) {
        lock(Sync) {
            if(active) {
                int failed = 0;
                if(!settingsRestored) failed += RestoreSettings(armedRegs, armedUwp, reason);
                settingsRestored = true;
                var tasks = new List<TaskItem>();
                foreach(TaskItem task in armedTasks) if(!task.Restored) tasks.Add(task);
                if(tasks.Count > 0) failed += RestoreTaskItems(tasks, false);
                int regCount = armedRegs.Count, uwpCount = armedUwp.Count, taskCount = armedTasks.Count;
                armedRegs.Clear(); armedUwp.Clear(); armedTasks.Clear();
                childReady = false; settingsRestored = false; settingsDueAt = DateTime.MinValue;
                active = false;
                try { if(File.Exists(JournalPath)) File.Delete(JournalPath); }
                catch(Exception ex) { Entry.Log("删除自启恢复记录失败：" + ex.Message); }
                DeleteBackupTask();
                Entry.Log("已恢复开机自启项（" + reason + "）：策略与文件夹 " + regCount + "，UWP " + uwpCount
                    + "，任务 " + taskCount + (failed > 0 ? "，失败 " + failed + " 项" : ""));
            } else if(File.Exists(JournalPath)) {
                RestoreJournal(reason);
            }
        }
    }

    // 只应由唯一的宿主进程调用，避免第二个实例唤回窗口时提前恢复。
    internal static void Recover() {
        lock(Sync) {
            if(File.Exists(JournalPath)) RestoreJournal("上次异常退出后的恢复");
            active = false;
        }
    }

    static RegistryKey HiveKey(string hive) {
        return hive == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
    }

    static void PlanReg(List<RegItem> list, string hive, string keyPath, string name,
                        object value, RegistryValueKind kind) {
        var r = new RegItem { Hive = hive, Key = keyPath, Name = name, Data = "",
            Kind = RegistryValueKind.String, NewValue = value, NewKind = kind };
        using(RegistryKey baseKey = HiveKey(hive))
        using(RegistryKey key = baseKey.OpenSubKey(keyPath, false)) {
            if(key != null) {
                r.KeyExisted = true;
                if(Array.IndexOf(key.GetValueNames(), name) >= 0) {
                    r.Existed = true;
                    r.Kind = key.GetValueKind(name);
                    object raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    r.Data = Encode(raw, r.Kind);
                }
            }
        }
        list.Add(r);
    }

    static string Encode(object raw, RegistryValueKind kind) {
        if(raw == null) return "";
        switch(kind) {
            case RegistryValueKind.DWord:
                return Convert.ToInt32(raw, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            case RegistryValueKind.QWord:
                return Convert.ToInt64(raw, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            case RegistryValueKind.Binary:
                return Convert.ToBase64String((byte[])raw);
            case RegistryValueKind.MultiString:
                return Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join("\n", (string[])raw)));
            default:
                return Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "";
        }
    }

    static object Decode(RegItem r) {
        switch(r.Kind) {
            case RegistryValueKind.DWord:
                return int.Parse(r.Data, CultureInfo.InvariantCulture);
            case RegistryValueKind.QWord:
                return long.Parse(r.Data, CultureInfo.InvariantCulture);
            case RegistryValueKind.Binary:
                return Convert.FromBase64String(r.Data);
            case RegistryValueKind.MultiString:
                return Encoding.UTF8.GetString(Convert.FromBase64String(r.Data)).Split(new[] { "\n" }, StringSplitOptions.None);
            default:
                return r.Data;
        }
    }

    static void ApplyReg(RegItem r) {
        using(RegistryKey baseKey = HiveKey(r.Hive))
        using(RegistryKey key = baseKey.CreateSubKey(r.Key)) {
            if(key == null) throw new Exception("无法写入注册表 " + r.Key);
            key.SetValue(r.Name, r.NewValue, r.NewKind);
        }
    }

    static void RestoreReg(RegItem r) {
        using(RegistryKey baseKey = HiveKey(r.Hive)) {
            if(r.Existed) {
                using(RegistryKey key = baseKey.CreateSubKey(r.Key)) {
                    if(key == null) return;
                    key.SetValue(r.Name, Decode(r), r.Kind);
                }
                return;
            }
            bool removeKey = false;
            using(RegistryKey key = baseKey.OpenSubKey(r.Key, true)) {
                if(key != null) {
                    key.DeleteValue(r.Name, false);
                    removeKey = !r.KeyExisted && key.ValueCount == 0 && key.SubKeyCount == 0;
                }
            }
            if(removeKey) {
                try { baseKey.DeleteSubKey(r.Key, false); } catch {}
            }
        }
    }

    static int RestoreSettings(List<RegItem> regs, List<UwpItem> uwp, string reason) {
        int failed = 0;
        for(int i = uwp.Count - 1; i >= 0; i--) {
            try { SetUwpState(uwp[i].Package, uwp[i].Task, uwp[i].State); }
            catch(Exception ex) {
                failed++;
                Entry.Log("恢复 UWP 自启项失败 " + uwp[i].Package + "/" + uwp[i].Task + " " + ex.Message);
            }
        }
        for(int i = regs.Count - 1; i >= 0; i--) {
            try { RestoreReg(regs[i]); }
            catch(Exception ex) {
                failed++;
                Entry.Log("恢复注册表自启设置失败 " + regs[i].Key + "\\" + regs[i].Name + " " + ex.Message);
            }
        }
        return failed;
    }

    static void ScanUwp(List<UwpItem> list) {
        try {
            using(RegistryKey root = Registry.CurrentUser.OpenSubKey(UwpPath, false)) {
                if(root == null) return;
                foreach(string pkg in root.GetSubKeyNames()) {
                    try {
                        using(RegistryKey package = root.OpenSubKey(pkg, false)) {
                            if(package == null) continue;
                            foreach(string task in package.GetSubKeyNames()) {
                                try {
                                    using(RegistryKey item = package.OpenSubKey(task, false)) {
                                        if(item == null) continue;
                                        object state = item.GetValue("State");
                                        if(state == null || item.GetValueKind("State") != RegistryValueKind.DWord) continue;
                                        int value = (int)state;
                                        // 2 = Enabled，4 = EnabledByPolicy；其余状态本来就不会在登录时运行。
                                        if(value == 2 || value == 4)
                                            list.Add(new UwpItem { Package = pkg, Task = task, State = value });
                                    }
                                } catch(Exception ex) { Entry.Log("检查 UWP 自启项失败 " + pkg + "/" + task + " " + ex.Message); }
                            }
                        }
                    } catch(Exception ex) { Entry.Log("检查 UWP 应用失败 " + pkg + " " + ex.Message); }
                }
            }
        } catch(Exception ex) { Entry.Log("扫描 UWP 自启项失败：" + ex.GetBaseException().Message); }
    }

    static void SetUwpState(string pkg, string task, int state) {
        using(RegistryKey root = Registry.CurrentUser.OpenSubKey(UwpPath, true)) {
            if(root == null) return;
            using(RegistryKey package = root.OpenSubKey(pkg, true)) {
                if(package == null) return;
                using(RegistryKey item = package.OpenSubKey(task, true)) {
                    if(item == null) return;
                    item.SetValue("State", state, RegistryValueKind.DWord);
                }
            }
        }
    }

    static dynamic NewService() {
        Type type = Type.GetTypeFromProgID("Schedule.Service");
        if(type == null) throw new Exception("Windows 任务计划程序不可用。");
        dynamic service = Activator.CreateInstance(type);
        service.Connect();
        return service;
    }

    static void ScanTasks(List<TaskItem> list) {
        dynamic service = NewService();
        try { WalkTasks(service, service.GetFolder("\\"), list); }
        finally { try { Marshal.FinalReleaseComObject(service); } catch {} }
    }

    static void WalkTasks(dynamic service, dynamic folder, List<TaskItem> list) {
        dynamic tasks = folder.GetTasks(1);
        int count = (int)tasks.Count;
        for(int i = 1; i <= count; i++) {
            dynamic task = null;
            try {
                task = tasks.Item(i);
                if(!(bool)task.Enabled) continue;
                string path = (string)task.Path;
                if(string.IsNullOrEmpty(path)) continue;
                // 系统内置任务位于 \Microsoft\Windows\ 下，保留它们以免影响会话基础功能。
                if(path.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase)) continue;
                dynamic triggers = task.Definition.Triggers;
                bool logon = false;
                double delay = 0;
                int tc = (int)triggers.Count;
                for(int j = 1; j <= tc; j++) {
                    dynamic trigger = triggers.Item(j);
                    if((int)trigger.Type != TriggerLogon) continue;
                    logon = true;
                    try {
                        string raw = (string)trigger.Delay;
                        if(!string.IsNullOrEmpty(raw)) {
                            TimeSpan span = XmlConvert.ToTimeSpan(raw);
                            if(span.TotalSeconds > delay) delay = span.TotalSeconds;
                        }
                    } catch {}
                }
                if(logon) list.Add(new TaskItem { Path = path, DelaySeconds = delay });
            } catch(Exception ex) {
                Entry.Log("检查计划任务失败：" + ex.GetBaseException().Message);
            } finally {
                if(task != null) try { Marshal.FinalReleaseComObject(task); } catch {}
            }
        }
        dynamic folders = folder.GetFolders(0);
        int fc = (int)folders.Count;
        for(int i = 1; i <= fc; i++) {
            dynamic sub = null;
            try {
                sub = folders.Item(i);
                WalkTasks(service, sub, list);
            } catch(Exception ex) {
                Entry.Log("检查计划任务文件夹失败：" + ex.GetBaseException().Message);
            } finally {
                if(sub != null) try { Marshal.FinalReleaseComObject(sub); } catch {}
            }
        }
    }

    static void SetTaskEnabled(dynamic service, string path, bool enabled) {
        int cut = path.LastIndexOf('\\');
        string folderPath = cut <= 0 ? "\\" : path.Substring(0, cut);
        string name = path.Substring(cut + 1);
        dynamic folder = service.GetFolder(folderPath);
        try {
            dynamic task = folder.GetTask(name);
            try { task.Enabled = enabled; }
            finally { try { Marshal.FinalReleaseComObject(task); } catch {} }
        } finally { try { Marshal.FinalReleaseComObject(folder); } catch {} }
    }

    static void SetTasksEnabled(List<TaskItem> items, bool enabled) {
        dynamic service = null;
        try {
            service = NewService();
            foreach(TaskItem item in items) {
                try { SetTaskEnabled(service, item.Path, enabled); }
                catch(Exception ex) {
                    Entry.Log((enabled ? "恢复" : "暂停") + "计划任务失败 " + item.Path + " "
                        + ex.GetBaseException().Message);
                }
            }
        } catch(Exception ex) {
            Entry.Log((enabled ? "恢复" : "暂停") + "计划任务失败：" + ex.GetBaseException().Message);
        } finally {
            if(service != null) try { Marshal.FinalReleaseComObject(service); } catch {}
        }
    }

    // 恢复到期任务；extendOnFailure 用于运行期间失败后稍后重试，结算时则直接计入失败。
    static int RestoreTaskItems(List<TaskItem> items, bool extendOnFailure) {
        int failed = 0;
        dynamic service = null;
        try {
            service = NewService();
            foreach(TaskItem item in items) {
                try {
                    SetTaskEnabled(service, item.Path, true);
                    item.Restored = true;
                } catch(Exception ex) {
                    failed++;
                    if(extendOnFailure) item.ReleaseAt = DateTime.UtcNow.AddSeconds(30);
                    Entry.Log("恢复计划任务失败 " + item.Path + " " + ex.GetBaseException().Message);
                }
            }
            if(failed == 0) Entry.Log("已恢复 " + (items.Count - failed) + " 个登录计划任务");
        } catch(Exception ex) {
            failed += items.Count;
            if(extendOnFailure) {
                DateTime retry = DateTime.UtcNow.AddSeconds(30);
                foreach(TaskItem item in items) item.ReleaseAt = retry;
            }
            Entry.Log("恢复计划任务失败：" + ex.GetBaseException().Message);
        } finally {
            if(service != null) try { Marshal.FinalReleaseComObject(service); } catch {}
        }
        return failed;
    }

    static void WriteJournal(List<RegItem> regs, List<UwpItem> uwp, List<TaskItem> tasks) {
        var doc = new XmlDocument();
        XmlElement root = doc.CreateElement("guard");
        root.SetAttribute("version", "1");
        doc.AppendChild(root);
        foreach(RegItem r in regs) {
            XmlElement el = doc.CreateElement("registry");
            el.SetAttribute("hive", r.Hive);
            el.SetAttribute("key", r.Key);
            el.SetAttribute("name", r.Name);
            el.SetAttribute("kind", r.Kind.ToString());
            el.SetAttribute("existed", r.Existed ? "1" : "0");
            el.SetAttribute("keyExisted", r.KeyExisted ? "1" : "0");
            el.InnerText = r.Data;
            root.AppendChild(el);
        }
        foreach(UwpItem u in uwp) {
            XmlElement el = doc.CreateElement("uwp");
            el.SetAttribute("package", u.Package);
            el.SetAttribute("task", u.Task);
            el.SetAttribute("state", u.State.ToString(CultureInfo.InvariantCulture));
            root.AppendChild(el);
        }
        foreach(TaskItem t in tasks) {
            XmlElement el = doc.CreateElement("task");
            el.SetAttribute("path", t.Path);
            root.AppendChild(el);
        }
        string temp = JournalPath + ".tmp";
        using(var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            doc.Save(stream);
        if(File.Exists(JournalPath)) File.Delete(JournalPath);
        File.Move(temp, JournalPath);
    }

    // 仅用于异常退出后的整单恢复，或暂停失败时回滚。
    static void RestoreJournal(string reason) {
        var regs = new List<RegItem>();
        var uwp = new List<UwpItem>();
        var tasks = new List<TaskItem>();
        try {
            var doc = new XmlDocument();
            doc.Load(JournalPath);
            foreach(XmlNode node in doc.DocumentElement.ChildNodes) {
                XmlElement el = node as XmlElement;
                if(el == null) continue;
                if(el.Name == "registry") {
                    var r = new RegItem();
                    r.Hive = el.GetAttribute("hive");
                    r.Key = el.GetAttribute("key");
                    r.Name = el.GetAttribute("name");
                    r.Kind = (RegistryValueKind)Enum.Parse(typeof(RegistryValueKind), el.GetAttribute("kind"));
                    r.Existed = el.GetAttribute("existed") == "1";
                    r.KeyExisted = el.GetAttribute("keyExisted") == "1";
                    r.Data = el.InnerText;
                    regs.Add(r);
                } else if(el.Name == "uwp") {
                    uwp.Add(new UwpItem {
                        Package = el.GetAttribute("package"),
                        Task = el.GetAttribute("task"),
                        State = int.Parse(el.GetAttribute("state"), CultureInfo.InvariantCulture)
                    });
                } else if(el.Name == "task") {
                    tasks.Add(new TaskItem { Path = el.GetAttribute("path") });
                }
            }
        } catch(Exception ex) {
            Entry.Log("读取自启恢复记录失败：" + ex.Message);
            try { File.Move(JournalPath, JournalPath + ".bad." + DateTime.Now.Ticks); } catch {}
            return;
        }

        int failed = 0;
        if(tasks.Count > 0) failed += RestoreTaskItems(tasks, false);
        failed += RestoreSettings(regs, uwp, reason);
        try { File.Delete(JournalPath); } catch(Exception ex) { Entry.Log("删除自启恢复记录失败：" + ex.Message); }
        DeleteBackupTask();
        Entry.Log("已恢复开机自启项（" + reason + "）：任务 " + tasks.Count + "，UWP " + uwp.Count
            + "，策略与文件夹 " + regs.Count + (failed > 0 ? "，失败 " + failed + " 项" : ""));
    }

    static void ScheduleBackup(double maxTaskDelaySeconds) {
        double delay = LoginWaitSeconds + SettingsGraceSeconds
            + Math.Max(0, Math.Min(MaxTaskDelaySeconds, maxTaskDelaySeconds)) + 120;
        DateTime start = DateTime.Now.AddSeconds(delay);
        dynamic service = null;
        try {
            service = NewService();
            dynamic root = service.GetFolder("\\");
            try { root.DeleteTask(BackupTaskName, 0); } catch {}
            string account = WindowsIdentity.GetCurrent().Name;
            dynamic def = service.NewTask(0);
            def.RegistrationInfo.Description = "桌面分身异常退出时恢复临时暂停的开机自启项";
            def.Principal.UserId = account;
            def.Principal.LogonType = 3;
            def.Principal.RunLevel = 1;
            def.Settings.AllowDemandStart = true;
            def.Settings.DisallowStartIfOnBatteries = false;
            def.Settings.StopIfGoingOnBatteries = false;
            def.Settings.StartWhenAvailable = true;
            def.Settings.ExecutionTimeLimit = "PT5M";
            def.Settings.DeleteExpiredTaskAfter = "PT0S";
            string startText = start.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            string endText = start.AddMinutes(5).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            dynamic trigger = def.Triggers.Create(TriggerTime);
            trigger.StartBoundary = startText;
            trigger.EndBoundary = endText;
            dynamic action = def.Actions.Create(0);
            action.Path = Application.ExecutablePath;
            action.WorkingDirectory = Entry.Root;
            action.Arguments = "--restore-guard";
            root.RegisterTaskDefinition(BackupTaskName, def, 6, account, null, 3, null);
            Entry.Log("已登记自启恢复备用任务，预计 " + start.ToString("yyyy-MM-dd HH:mm:ss") + " 自动兜底恢复");
        } catch(Exception ex) {
            Entry.Log("登记自启恢复备用任务失败（仍会随宿主退出恢复）：" + ex.GetBaseException().Message);
        } finally {
            if(service != null) try { Marshal.FinalReleaseComObject(service); } catch {}
        }
    }

    static void DeleteBackupTask() {
        dynamic service = null;
        try {
            service = NewService();
            dynamic root = service.GetFolder("\\");
            try {
                dynamic task = root.GetTask(BackupTaskName);
                if(task != null) {
                    try { Marshal.FinalReleaseComObject(task); } catch {}
                    root.DeleteTask(BackupTaskName, 0);
                }
            } catch {}
        } catch {} finally {
            if(service != null) try { Marshal.FinalReleaseComObject(service); } catch {}
        }
    }
}
