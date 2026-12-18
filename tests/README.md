# 验证

用一条龙的虚拟环境，在本仓库根目录执行以下 PowerShell 命令。将第一行换成自己的一条龙安装目录。

```powershell
$od = 'D:\ZZZ_Auto'
$env:PYTHONPATH = Join-Path $od 'src'
& "$od\.venv\Scripts\python.exe" -m unittest discover -s tests
```

自动测试只验证 GUI 注册、运行限制、后台静音逻辑和本机构建，不连接 Windows 会话。实际测试步骤如下。

1. 用一条龙加载插件，确认侧栏只有一个入口，日常列表不含桌面分身。
2. 取消连接，检查未创建子会话。确认连接后登录，在分身核对 GUI 已打开，且没有递归的分身入口。
3. 保持游戏在分身前台，最小化分身。检查本地仍能正常输入，并在分身内验证一条龙能识别画面、按 Esc 打开菜单、点击返回。
4. 切到其他窗口、最小化和点击后台运行，检查 Windows 音量合成器中仅分身自动静音。回到前台检查恢复，并验证原本静音的状态不会被清除。
5. 从托盘和主界面分别恢复分身，重复连接应显示原会话。最后保存工作，通过关闭确认注销本次分身。

## 精简桌面验证

`WorkspaceTests.cs` 使用真实 RDP 控件，仅读写本次控件配置，不调用 Connect。用 Windows PowerShell 从仓库根目录运行。

```powershell
$sources = Get-ChildItem desktop_session\native\*.cs | ForEach-Object FullName
$test = Join-Path $env:TEMP ("WorkspaceTests-" + [guid]::NewGuid().ToString('N') + ".exe")
& "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /platform:x64 /main:WorkspaceTests "/out:$test" tests\WorkspaceTests.cs $sources
if ($LASTEXITCODE -eq 0) { & $test }
```

实机验收需要新登录。登录前记下主桌面云盘进程和自启动项。检查标题中的桌面模式，等待至少 90 秒后确认分身中没有常规 Explorer 桌面和第二份云盘，主桌面云盘未收到重复启动请求，主桌面自启动项未变。验证分身内一条龙的打开、最小化和唤回，关闭分身后单独验证普通模式。
