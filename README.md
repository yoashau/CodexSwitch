# CodexSwitch

在 Windows 上运行 `CodexSwitch.exe`。应用启动时读取本机账号并列出可选远端。

1. 从远端列表选择一个 WSL 发行版或 SSH 主机。SSH 列表来自 Windows 当前用户的 `.ssh/config` 及其中的 `Include`。
2. 在两侧分别点「保存当前」或「添加账号」。添加账号通过对应环境的 Codex CLI 生成设备码，在隔离的临时 Codex home 登录。账号按 ChatGPT 用户和工作区匹配。
3. 选好账号，点「切换两端账号」。如果远端仍在使用旧账号，等远端任务结束并退出 ChatGPT Desktop，再点「重启远端 Codex」。随后打开 Desktop 并重新连接。

「按需连接」在远端操作完成后关闭连接。「保持连接」复用当前选中目标的辅助进程，切换目标或退出时关闭。远端辅助脚本内置于 EXE，连接后通过标准输入加载。Windows 账号档案由当前用户的 DPAPI 加密，Linux 账号档案位于对应 Codex home 的 `codexswitch-profiles`，目录权限为 `0700`，文件权限为 `0600`。远端消息只包含必要的身份信息、设备码和操作结果。

「重启远端 Codex」优先使用 Codex 的 daemon 重启命令。遇到由 Desktop SSH 直接启动的非托管后台时，程序核对控制套接字的进程归属、Codex 目录和活动任务，然后只停止该进程。Desktop 下次连接时会启动新后台。 [Codex SSH 非托管后台问题](https://github.com/openai/codex/issues/57588)

Windows 和所选远端各自使用独立的 Codex home 和文件型 `auth.json`。远端需要 Python 3.11+。添加账号需要启用设备码登录。Windows 优先使用 ChatGPT Desktop 自带的 Codex 引擎，也可以使用 PATH 上的 Codex CLI。远端使用该环境安装的 Codex CLI。SSH 使用当前 Windows OpenSSH 配置，主机需要已通过密钥校验并支持非交互认证。

## 构建和验证

在 Windows PowerShell 中运行：

```powershell
# 仅构建到 artifacts/CodexSwitch.exe 并执行自检
.\scripts\build.ps1

# 构建并安装到本机 NTFS 目录（%LocalAppData%\Programs\CodexSwitch）与开始菜单
# 避免直接从 \\wsl.localhost 网络路径运行未签名 EXE 反复触发 SmartScreen
.\scripts\install.ps1 -Launch
```

也可以直接使用命令行发布：

```powershell
dotnet publish src/CodexSwitch.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o artifacts
```

`python3 tests/verify_remote.py` 使用临时目录和虚构凭据验证 Linux 辅助进程。可以用 `--wsl <发行版>` 验证 WSL 通道，需在该 WSL 发行版中运行。Windows 下的 `CodexSwitch.exe --self-test <结果路径>` 验证 DPAPI、账号切换、SSH 别名解析和设备码界面。

## 实现参考

- Windows 端参考 liuzhao1225 的凭据保存、身份校验和客户端重载流程。 [SwitchService](https://github.com/liuzhao1225/codex-account-switcher/blob/main/Sources/SwitcherCore/SwitchService.swift)
- Linux 端参考 Codexchange 的独立登录目录和设备码流程。 [Linux 实现](https://github.com/ElysiaTT/codexchange/blob/main/unix/codex-auth-profile.py#L240-L272)
- 文件存储和设备码要求来自 OpenAI 的认证文档。 [Codex 认证](https://learn.chatgpt.com/docs/auth)
