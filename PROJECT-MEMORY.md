# PROJECT-MEMORY — DeepSeek Harness 管理器

> 这份文件是这个项目的**记忆档案**：项目在做什么、已经做到哪、有哪些踩过的坑、怎么发布，
> 以及**每次任务完成后追加一条任务记录**，方便后续自己或别人接手。
>
> 维护约定见文末「维护规则」。最后更新：**2026-12-07**（记录 v1.2.9 源码改动后的状态）。

---

## 1. 这个项目是什么

一个 Windows 桌面小工具（**C# WinForms，单文件 exe，.NET Framework 4.8，零第三方依赖**），
用来一键管理本机的 **DeepSeek Harness（`dsh web`）** 服务：

- 多实例管理（不同端口/绑定地址）、启动/停止/重启/打开浏览器、看门狗自动重启、开机自启、托盘常驻
- 实时日志查看（按级别着色）、诊断页（node/dsh 路径与版本、DSH_HOME、启动命令、**本机 DSH 服务扫描**）
- 浅色 / 深色 / 跟随系统三套主题（含自绘对话框、菜单、消息框的深色适配）
- **局域网访问**：把实例绑定到某个真实网卡 IP，供同一局域网的其他设备访问（带令牌链接）
- 通过 `release.ps1` 一键发布：编译 → 签名（自签名 + 时间戳）→ 便携 zip + 安装版 exe → GitHub Release

仓库：`https://github.com/wuxingyuyouxing/DeepSeek-Harness-Manager`（公开）
发布页：`https://github.com/wuxingyuyouxing/DeepSeek-Harness-Manager/releases`

---

## 2. 代码地图（都在根目录，少数在 tools/）

| 文件 | 作用 | 说明 |
|---|---|---|
| `Manager.cs` | **主程序全部源码**（约 5900 行，单文件） | 手写全部 UI 控件（`BaseControl` 派生），不依赖设计器 |
| `tools/Setup.cs` | 安装器源码 | 通过 `/resource` 内嵌便携 zip（`tools/payload.zip`） |
| `build.ps1` | 只编译 exe（无 SDK，用系统 `csc.exe`） | `/codepage:65001`，`Manager.cs` 是 UTF-8 **无 BOM** |
| `release.ps1` | **完整发布**（见第 5 节） | 需要 PowerShell 7；`-DryRun` 只构建打包签名 |
| `start-dsh.ps1` / `start-dsh.vbs` / `stop-dsh.ps1` | 旧版命令行启动器（保留作后备） | `start-dsh.vbs` 给桌面快捷方式用 |
| `README.md` | 用户文档 | 含版本号与安装包文件名，**发布前置校验会检查** |
| `CHANGELOG.md` | 更新记录 | 顶部小节会被**原样发布为 Release 说明** |
| `config.json` | 实例与设置（运行时生成，**已在 .gitignore**） | 不要提交 |
| `dist/` | 发布产物（已 gitignore） | 便携 zip / 安装版 exe / checksums.txt |
| `runtime/node/` | 随包便携 Node（已 gitignore，构建时下载校验） | |
| `docs/`、`assets/` | 截图与品牌素材 | |
| `logs/` | 服务日志、崩溃日志、`manager.log`（已 gitignore，30 天自动清理） | |

`Manager.cs` 主要类型（按出现顺序）：`Program` → `Ui`/`Theme`/`Native`/`Anim`/`Draw`/`Settings`
→ 控件（`BaseControl`、`PillButton`、`SwitchControl`、`StatusPill`、`StatCard`、`SectionLabel`、
`SidebarItem`、`LogView`、`FadeOverlay`）→ 对话框（`ThemedForm`、`InstanceEditorDialog`、
`InstanceDeleteDialog`、`LanAccessDialog`、`ThemedMsgDialog`）→ `Lan`/`MenuTheme`/`MsgBox`
→ `DshService`（进程/探测/扫描）→ `UpdateService` → `Cli` → `MainForm`（页面与业务）。

---

## 3. 怎么构建、怎么跑

```powershell
# 编译（产出根目录 DeepSeek-Harness-Manager.exe；首次需联网下载便携 Node）
powershell -ExecutionPolicy Bypass -File build.ps1

# 运行（GUI）
.\DeepSeek-Harness-Manager.exe
# 最小化到托盘启动
.\DeepSeek-Harness-Manager.exe --minimized

# 命令行（脚本/自动化用；退出码 0=成功）
.\DeepSeek-Harness-Manager.exe --cli status  --port 3080
.\DeepSeek-Harness-Manager.exe --cli start   --port 3099
.\DeepSeek-Harness-Manager.exe --cli stop    --port 3099
.\DeepSeek-Harness-Manager.exe --cli doctor          # 环境自检（会打印到自身日志，winexe 无控制台）
```

---

## 4. 关键设计 & 踩过的坑（**改代码前务必读**）

### 4.1 状态探测与轮询（最核心，出过两次大 bug）
- `DshService.Detect(rt)`：**先查本机 TCP 监听表**（`Native.GetPidByPort`）——当绑定地址是 IPv4 字面量
  且端口无监听者时，直接返回 `Stopped`，**不做 HTTP 探测**。原因：向未监听端口发 HTTP 要等 TCP 连接
  失败，实测单次 **2.05s**，比 2s 轮询间隔还长。
- `GetPidByPort` 返回：`>0` 有监听、`0` 查询成功但无监听、**`-1` 查询失败**（别把 -1 当 "无监听"）。
- `PollStates()`（UI 线程，2s）：`Detecting` 在途标记（30s 超时作废，防卡死冻结状态）+ 序号
  `DetectSeq`/`DetectApplied`。**结果只与"已回写序号"比较**（`seq <= DetectApplied` 才丢弃）——
  曾经与"最新发出的序号"比较，导致慢探测永远被丢弃 → UI 永远停在「检测中…」。
- 启停/重启/安装前调用 `rt.InvalidateProbes()` 作废在途探测，防止旧结果把状态改回去。

### 4.2 右键菜单（v1.2.6 的回归，教训最深）
- **不能**在 `ContextMenuStrip.Closed` 里同步 `Dispose()`：Closed 触发时菜单还在处理这次点击，
  释放后继续走 `SetVisibleObject → CreateHandle` 会抛 `ObjectDisposedException`（曾连刷 23 条崩溃日志，
  菜单全失效但进程不崩）。
- **实测事件顺序是 `Closed` 先于 `Click`**（Closed 在关闭流程开始就触发），所以"在 Click 里记录选中项、
  在 Closed 里执行"会**丢动作**。
- 正确做法（现状）：每个菜单项在自己的 `Click` 里 `BeginInvoke` 到 UI 队列执行动作，`Closed` 只负责
  同样延后地释放菜单（`DeferMenuAction`）。

### 4.3 日志页
- 日志文件命名 `<名字slug>-<端口>-<yyyyMMdd>-<HHmmss>.{out,err}.log`，**按端口匹配**（不是按名字）——
  实例改名后历史日志才不会消失。匹配用正则锁结尾，避免 `x-3080` 这类名字误匹配。
- 单次最多读 64KB（`LogChunk`）；**首次**读一个文件时直接定位到末尾 64KB 并对齐行边界（否则 1MB 日志
  要 20 秒才追上）；跨轮询保留不完整 UTF-8 尾部字节（`logCarry`）。
- 没有匹配到日志时显示一行空状态说明（`logEmptyHintShown`，有日志后自动清掉占位）。

### 4.4 局域网访问（v1.2.8 重做为真功能）
- dsh 2.x 策略：**拒绝 `--host 0.0.0.0`**（报 `bind one concrete IPv4 or IPv6 address instead`），
  必须绑**具体网卡 IP**。旧实现只是"猜一个 IP 显示出来"，且会选到 VirtualBox 虚拟网卡 → 完全误导。
- `Lan.Candidates()`：排除回环 / `169.254.*` / 虚拟网卡（VirtualBox、VMware、Hyper-V、Docker、WSL、TAP、
  TUN、ZeroTier、Tailscale…），默认网关所在网卡优先，可手动切换。
- 开启 = 把实例 `Cfg.Host` 改成该 IP → `Settings.Save()` → **重启服务**（`--host` 只在启动时生效）；
  关闭 = 改回 `127.0.0.1` 重启。令牌 URL 从 dsh stdout 抓取（`rt.AuthUrl`），「复制访问链接」用它。
- 安全提示必须保留：明文 HTTP + 令牌在 URL 里，dsh 自己在 stderr 也会警告。
- **注意**：如果正在用某个实例托着当前会话（例如开发时 GUI 就跑在 3080/10099 上），**不要重启那个实例**，
  测局域网功能请用临时端口（如 3099）并事后清理。

### 4.5 深色模式（自绘为主，系统控件要单独处理）
- 自绘控件（`BaseControl` 派生）在 `OnPaint` 里读 `Theme.Current`，主题切换天然跟随。
- `Label` 必须 `AutoSize=false` + **显式 Location**：`Label` 默认 `AutoSize=true`，连 `Size` 都失效，
  不设 Location 会全部叠在 `(0,0)`（曾经"绑定地址/端口"标签因此隐形）。
- 系统控件要额外处理：
  - `ContextMenuStrip` → 自定义 `ThemedMenuRenderer`（**`OnRenderItemText` 必须调 `base`**，
    否则菜单空白无字）；
  - 对话框标题栏 → `ThemedForm.OnHandleCreated` 里 `DwmSetAttribute(19/20)`；
  - `RichTextBox` 滚动条 → `SetWindowTheme(hwnd,"DarkMode_Explorer",null)`；
  - 系统 `MessageBox` 无法换肤 → 统一用自绘 `MsgBox`（见 4.6）。
- 页面 `Paint` 里画的文字（概览页左上角实例名）**不受子控件 Invalidate 影响**，
  改 `selected` 后要显式 `页面.Invalidate()`。

### 4.6 消息框
- 全部 26 处调用已是 `MsgBox.Show(...)`（自绘 `ThemedMsgDialog`：主题底色、深色标题栏、语义图标、
  Enter=默认按钮、Esc=取消/否）。
- `MsgBox.Show` 内部**兜底**必须写 `System.Windows.Forms.MessageBox.Show` 全名——批量重命名曾把它换成
  自己 → 无限递归。
- 自绘按钮是 `PillButton`，**UI 自动化（UIA）无法识别**（鼠标/键盘没问题），写自动化测试时注意。

### 4.7 实例数据与交互规则
- **host:port 唯一**（`localhost` 归一化为 `127.0.0.1` 再比较）：同一端口就是同一个服务，重复实例会互相
  干扰；新增/编辑时拦截（`ValidateInstanceConfig` + 对话框 `Validator` 钩子，失败保持对话框打开不丢输入），
  名字重名自动加后缀（`UniqueInstanceName`），启动时检测存量重复并提供一键清理。
- **删除实例**：服务在跑时三选一（`InstanceDeleteDialog`）——停止并删除 / 仅删除 / 取消；
  删除只删配置条目，不删服务（除非选了"停止并删除"）。
- **本机 DSH 服务扫描**（`DshService.ScanLocalServices`）：判据是 `node 进程 + dsh 的 bin.js 入口 +
  确实在监听端口`（**dsh 会派生 `node_modules/.../runner.js` 子进程，也含 "dsh" 字样但不监听，必须排除**）。
  诊断页列出并支持「纳入管理」/「停止」；概览页汇总 + 未纳管橙色告警；30 秒后台扫描一次。
- `StatCard` 数值过长会自动缩小字号（长 IP）。

### 4.8 其他容易踩的
- **exe 被占用**：管理器在运行时 `build.ps1`/`release.ps1` 无法写 exe —— 先关管理器（关管理器不会停服务）。
- **单实例互斥体**：`Program` 用静态 `Mutex` 保证单实例，`ReleaseMutex` 在 `FormClosed`。
- **文件编码**：五个 `.ps1` 必须 **UTF-8 带 BOM**（PS 5.1 会按 ANSI 读无 BOM 脚本导致解析失败）；
  `Manager.cs`/`tools/Setup.cs` 无 BOM（csc `/codepage:65001`）；`README.md`/`CHANGELOG.md` 无 BOM，
  `release.ps1` 用 `Get-Content -Encoding UTF8` 读。
- **别往仓库根丢临时文件**：`release.ps1` 用 `git add -A` 提交，任何 `x.png` 之类都会被发出去。
- **诊断页显示的是缓存**：node/dsh 展示来自 `DshService.NodeExe/BinJs/NodeVersion/DshVersion`，只有
  `Resolve()` 会更新。手动改路径后必须后台重新 `Resolve` 再刷新页面（`Resolve` 内有最长 8s 的进程调用，
  不能放 UI 线程）——v1.2.9 前"选择路径/重新检测"都只重绘页面，导致功能看起来不生效。
- **`Resolve` 的静态结果有并发风险**：`NodeExe/BinJs` 是静态字段，启动（`StartAsync` 里的 `Start`）与
  后台重新解析可能并发。`Resolve` 已用 `ResolveLock` 串行化，启动必须用 `Resolve(rt, out node, out dsh)`
  返回的成对局部值，**不要**在 `Resolve` 返回后再读静态字段（否则可能读到被覆盖的组合）。

---

## 5. 发布流程（每次发版照做）

### 5.1 发版前
1. 改 `CHANGELOG.md`：**顶部**新增 `## vX.Y.Z（YYYY-MM-DD）` 小节（这节会被原样发布为 Release 说明）。
2. bump 版本号：`Manager.cs` 与 `tools/Setup.cs` 的 `AssemblyVersion`/`AssemblyFileVersion`。
3. 同步 `README.md`：`当前版本：**vX.Y.Z**`、`...-Setup-vX.Y.Z.exe`、`...-Portable-vX.Y.Z.zip`。
   （以上四项 `release.ps1` 会强制校验，不一致直接中止）
4. **代码审查（约定，必做）**：用 TRAE-code-review 审查自上一版本 tag 以来的改动
   （`git diff <上一版tag>..HEAD`；未提交时用工作区 diff）；发现的问题修复并复编 0 error 0 warning 后再继续。
5. **关掉运行中的管理器**（释放 exe），确认 `git status` 无未跟踪临时文件。
6. 可选：先 `-DryRun` 跑一遍（只构建/打包/签名/校验和，不发布）。

### 5.2 发布
```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File release.ps1            # 正式发布
pwsh -NoProfile -ExecutionPolicy Bypass -File release.ps1 -DryRun    # 只构建，不发布
pwsh -NoProfile -ExecutionPolicy Bypass -File release.ps1 -Draft     # 草稿 Release
```
它依次做：读版本 → 四项一致性校验 → 便携 Node 准备（缺失才下载 + SHA256 校验）→ 编译 → 签名主程序
→ 打便携 zip → 编译安装版（内嵌 payload）→ 签名安装版 → 生成 `dist/checksums.txt` → `git add -A` +
`commit "Release vX.Y.Z"` → `git tag` → push main + tag → 用 GitHub API 建 Release 并上传 3 个资产。

**凭据**：优先 `$env:GITHUB_TOKEN`，否则 `git credential fill`（本机 Git Credential Manager 里存着
`gho_…` 令牌，scope: `gist, repo, workflow`，push 权限已验证）。

**签名**：自签名证书 `CN=DeepSeek Harness Manager`（2029-08 到期，可能存在 `Cert:\CurrentUser\My`）。
`Get-AuthenticodeSignature` 的 `Status=UnknownError`（UntrustedRoot）**属预期**，不是失败；关键是
`SignerCertificate` 和 **`TimeStamperCertificate` 必须都存在**——时间戳 HTTPS 端点会"静默失败"
（不报错也不加时间戳），脚本已做 HTTPS→HTTP 回退并逐个验证时间戳。

### 5.3 发布后校验（建议每次都做）
```powershell
# 1) API 看 tag/draft/资产，并用 digest 与本地文件比对
$rel = Invoke-RestMethod "https://api.github.com/repos/wuxingyuyouxing/DeepSeek-Harness-Manager/releases/tags/vX.Y.Z" -Headers @{Authorization="token $pw"}
$rel.assets | ForEach-Object { $_.name; $_.size; $_.digest }
# 2) 仓库：git status 干净；远程 main 与 tag 指向同一个 Release 提交
git ls-remote origin refs/heads/main refs/tags/vX.Y.Z
```

### 5.4 网络不稳时的兜底（2026-09 遇到过两次）
`git push` 偶发 `Recv failure: Connection was reset` / `Could not connect to server`（同时
`Invoke-WebRequest https://github.com` 正常、`Test-NetConnection github.com:443` 为 False）。
恢复步骤：
1. 确认远程没有被推上去（`git ls-remote origin refs/heads/main`）；
2. `git tag -d vX.Y.Z`（本地已建 tag）；
3. 用带重试的推送脚本（`main` 与 tag 各自重试），推送成功后用 **GitHub API** 建 Release 并上传
   `dist/` 里的三个资产（API 通路稳定）。等价于 `release.ps1` 第 7~8 步，不必重跑整个构建。

---

## 6. 版本历史与已完成的工作

| 版本 | 日期 | 主要内容 |
|---|---|---|
| v1.1.0 → v1.2.3 | 2026-08 | 项目起步：单文件 GUI、多实例、日志查看、看门狗、三套主题、安装器、GitHub Release 流程 |
| v1.2.5 | 2026-09-10 | 兼容 dsh 0.1.2-rc 的**令牌鉴权**：401 视为在线、抓带 token 的 URL、Probe 跟随 303+Cookie |
| **v1.2.6** | 2026-09-10 | 代码审查加固（回调崩溃、日志 64KB/UTF-8 边界、EnsureAuthUrl、看门狗失败反馈、安装器卸载安全、编码与 BOM、release 可靠性）＋ 修「未启动服务时永远显示检测中」 |
| **v1.2.7** | 2026-09-23 | 右键菜单回归修复、实例唯一性、编辑器对话框布局重做、日志按端口匹配、删除实例三选一、本机 DSH 服务扫描、深色模式 5 项 |
| **v1.2.8** | 2026-10-23 | 局域网访问改为真功能（选主网卡、开启/关闭并重启、复制令牌链接）、切换实例后标题不更新、StatCard 缩字号 |
| **v1.2.9** | 2026-12-07 | 手动 node/dsh 路径：选后后台重解析并刷新、选择时校验（失败不保存）、「自动」清除按钮、失效回退提示 |

### 我在这个项目里做过的（按时间，供接手的人了解上下文）
1. **v1.2.6 发布**（2026-09-23）：定位并修复"没有启动服务时一直显示检测中"——向未监听端口的 HTTP
   探测要 2.05s ＞ 2s 轮询间隔，而旧的序号守卫拿结果与"最新发出的序号"比较，导致**每个结果都被判过期**
   丢弃。改为：`Detect` 先查 TCP 监听表（无监听直接 Stopped）+ 序号守卫改为与"已回写序号"比较。
   期间修了 release.ps1 的 PS5.1 编码/BOM 问题、签名时间戳静默失败、便携包漏装签名说明。
2. **代码审查 → v1.2.6 收尾**：两个只读子代理复审 Manager.cs 与脚本，按结论修了 6 处（含
   `GetPidByPort` 的 -1 语义、Stop 与探测竞争、日志首屏落后、动画 TickCount 回绕、递归删除保护）。
3. **v1.2.7**（2026-09-23）：修 v1.2.6 引入的右键菜单崩溃（`Closed` 里同步 Dispose + 实测
   `Closed` 先于 `Click`）；实例唯一性/重名去重/存量清理；编辑器对话框布局；日志按端口 + 空状态；
   删除实例三选一；**本机 DSH 服务扫描**（含排除 dsh 内部 runner 子进程）；深色模式全面整改
   （对话框标题栏、右键/托盘菜单、26 处消息框自绘、诊断滚动条、关于页排版）。
4. **局域网访问卡"真有用吗"**（2026-10-23）：实测 dsh 0.2.1-rc.2 拒绝 `0.0.0.0`、只接受具体网卡 IP，
   于是把这张"装饰性"的卡重做成功能：`Lan.Candidates()` 选主网卡（排除虚拟网卡/APIPA）+
   `LanAccessDialog`（开启并重启 / 关闭 / 复制令牌链接）+ 卡片如实反映绑定状态 + 诊断页清单与安全提示。
   实测 `--host 192.168.135.145 --port 3099` 监听成功、带令牌 200 / 不带令牌 401。
5. **v1.2.8 发布**（2026-10-23）：bump 版本、发布、校验资产 digest 与远程指针（那次网络正常，一次跑完）。
6. 另修：切换实例后概览页标题不刷新（页面 Paint 未重绘）、`StatCard` 长值截断。

---

## 7. 当前状态（2026-12-07）

- 代码：`main` = tag `v1.2.8`（`617e4d2`）；工作区**有未提交改动**：`Manager.cs`/`tools/Setup.cs`/
  `CHANGELOG.md`/`README.md` 已改为 v1.2.9，`PROJECT-MEMORY.md` 为新增未跟踪文件。版本 1.2.9.0。
- 发布：v1.2.8 已发布（Portable / Setup / checksums 三个资产，digest 与本地一致，均已签名 + 时间戳）；
  **v1.2.9 尚未打 tag / 未发布**。
- 本机运行：管理器 GUI 已用新构建的 1.2.9 重新启动（验证时曾临时关闭）；`DSH-1` 实例（`127.0.0.1:3080`）
  当前为停止状态（`config.json` 里 `ManualStopped=true`，3080 无监听）；主题 `system`。
- 构建产物：根目录 `DeepSeek-Harness-Manager.exe` = 1.2.9；`dist/` 仍只有 v1.2.8 的包（未重新打包/发布）。
- 已知：README 的 FAQ「局域网访问不受支持」仍停留在旧版描述（v1.2.8 起已是真功能），下次改 README 时顺手修正。

## 8. 待办 / 已知限制

- 局域网访问是**明文 HTTP + 令牌在 URL**（dsh 自身设计），只在可信网络使用；网卡列表只列 IPv4。
- `MsgBox`/对话框按钮是自绘控件 → UIA 自动化不可识别（人工操作正常）。
- 本机服务扫描间隔硬编码 30 秒；未纳管服务的快捷按钮最多显示 4 个（超出提示"还有 N 个"）。
- 深色滚动条依赖 `DarkMode_Explorer`（Win10 1809+），更老的系统会退回浅色滚动条。
- 自签名证书 → 对方首次运行仍会看到 SmartScreen「未知发布者」（见 `dist/数字签名说明.md`）。
- 便携 Node 下载在 `build.ps1`/`release.ps1` 两处各自实现（有重复代码），如需改动记得**同时改两处**。

---

## 9. 任务记录

> 规则：**每次任务完成后在下面追加一条**（最新的放最上面）。写清：日期、做了什么、怎么验证的、
> 遗留/风险。这样下一个人（或未来的我）只看这一节就能知道进度。

### 2026-12-07 · 约定：每次版本发布前做代码审查
- 用户约定：今后**每个版本发布前**都执行一次通用代码审查（TRAE-code-review）。
- 范围：自上一版本 tag 以来的全部改动（`git diff <上一版tag>..HEAD`；未提交时含工作区改动）。
- 流程：审查 → 修复问题 → 复编 0 error 0 warning → 再进入 `release.ps1`。
- 已写入第 5.1 节发布流程与第 10 节维护规则；仅文档约定，未改代码。

### 2026-12-07 · v1.2.9：手动 node/dsh 路径可用性修复
- 背景：确认「手动指定 node.exe / dsh 入口」时发现——启动链路（`Resolve` → `Start`）确实使用手动路径，
  但诊断页只显示 `DshService` 缓存，选择路径和「重新检测」都不重新解析，页面一直是旧值（新建配置下
  显示"未找到 ✗"），功能看起来不可用。
- 改动：新增 `ReresolveAndRefresh()`（后台 `Resolve` + `SafeInvoke` 刷新诊断/概览/关于，带重入保护与
  pending 补跑）；「重新检测」改走它；选择文件先异步 `--version` 校验，失败弹窗且不保存；路径行新增
  「自动」按钮清除手动指定；`Resolve` 记录 `ResolveWarn`（手动路径不存在→已回退），诊断页黄字提示。
  代码审查后追加：`Resolve` 加 `ResolveLock` 串行化并新增 `Resolve(rt, out node, out dsh)`，`Start`
  改用成对局部值（避免后台重新解析与启动并发时 node/dsh 组合错配）；校验超时（15s）与“文件无效”
  分开提示，超时可选「仍然保存」；校验期间两行「选择」一起锁定，避免 dsh 用尚未保存的新 node 校验。
- 验证：csc 编译 0 error 0 warning（含审查修复后复编）；根目录 exe 已由 `build.ps1` 重新构建为 1.2.9
  并重启管理器；用临时目录副本 + 临时 `config.json`（不碰真实配置）做 GUI 实测：诊断页浅/深色布局与
  「自动」按钮正常；点「自动」清空 NodePath 并重新解析、按钮转灰；把 cmd.exe 改名成 node.exe 选择 →
  弹「路径无效」且配置未写入；手动路径指向不存在文件 → 诊断页黄字回退提示、node 行显示自动找到的路径。
  另用临时配置实测 `--cli start --port 3099`，进程命令行确认使用手动 node/dsh（便携 v22.23.2），
  监听/停止正常，未触碰 3080。
- 遗留：**选有效文件成功**与**校验超时→仍然保存**两条 GUI 点击路径未完成自动验证（系统文件对话框
  自动化输入/坐标点击未命中）；v1.2.9 尚未打 tag / 发布。

### 2026-12-07 · 建立项目记忆文件
- 新增本文件 `PROJECT-MEMORY.md`，并在 `README.md` 的「仓库结构」表里登记。
- 汇总了项目定位、代码地图、构建/发布流程、关键设计坑（探测/菜单/日志/局域网/深色/消息框/编码）、
  版本历史与我的工作记录、当前状态、待办。
- 验证：核对 `git log`/`git status`/版本号/`dist` 产物/`config.json` 与实际运行状态，与文中一致。
- 遗留：本文件与 README 的这次改动尚未提交（下次 `release.ps1` 会随版本一起提交）。

### 2026-10-23 · v1.2.8 发布
- bump 1.2.8（Manager.cs / Setup.cs / README / CHANGELOG），`release.ps1` 一次跑完。
- 验证：API 返回的 3 个资产 digest 与本地一致；远程 main 与 tag 均指向 `617e4d2`。

### 2026-10-23 · 局域网访问改为真功能 + 实例标题刷新修复
- 见第 6 节第 4、6 条。验证：3099 临时实例绑 `192.168.135.145` 成功、带令牌 200 / 无令牌 401、
  关闭后回到回环；切实例后标题即时更新；深色/浅色均正常；3080（当时托着会话的服务）全程未动。

### 2026-09-23 · v1.2.7 发布
- 见第 6 节第 3 条与 v1.2.7 的 CHANGELOG 小节。验证：右键菜单编辑/删除均正常、崩溃日志不再新增、
  重复实例被拦截、日志改名后仍可见、深色模式逐项截图采样确认。

### 2026-09-23 · v1.2.6 发布（含状态轮询修复与代码审查整改）
- 见第 6 节第 1、2 条与 v1.2.6 的 CHANGELOG 小节。

---

## 10. 维护规则（接手必读）

1. **改动前**先读第 4 节（尤其是 4.1 探测、4.2 菜单、4.3 日志、4.5 深色、4.8 编码这几条，都是踩过的坑）。
2. **每次改动**：更新 `CHANGELOG.md` 顶部小节；必要时 bump 版本（`Manager.cs` + `tools/Setup.cs`）
   并同步 `README.md`；发布流程见第 5 节。
3. **每次任务结束**：在第 9 节顶部追加一条任务记录（日期 / 做了什么 / 怎么验证 / 遗留）。
4. **验证方式**（本项目一贯做法，建议保持）：
   - 编译必须 0 error 0 warning；
   - 涉及 UI 的改动要真机截图确认（浅色 + 深色两种主题都看）；
   - 探测/轮询类改动要实测耗时（例如空端口、运行中端口各测几次）；
   - 状态类改动看 `logs/crash-*.log` 是否新增（0 条或数量不变为准）。
5. **提交/发布**前确认：管理器已关闭（否则 exe 被占用）、`git status` 无临时文件、
   `config.json` 与 `logs/` 不会被提交（已在 .gitignore）。
6. **每次发版前必须做一次代码审查**（用户约定，2026-12-07）：审查自上一版本 tag 起的全部改动
   （`git diff <上一版tag>..HEAD` 或工作区 diff），问题修复并复编 0 error 0 warning 后才允许运行
   `release.ps1`。审查偏重正确性、并发与回归，不替代第 4 条的验证方式。
