# 自启守护 AutoGuard 1.1

> 📌 **关于文件名**：对外叫「自启守护 AutoGuard」，但程序文件名仍是 `PiAgentTray.exe`、安装目录仍是 `%LOCALAPPDATA%\Programs\PiAgent`。这是**刻意保留**的——改内部名称会与旧版计划任务/快捷方式/卸载登记冲突，需要整套迁移；现在这样升级不冲突、卸载不掉错、数据不丢。

把任意 **npm 包 / node 脚本 / .bat / .ps1 / .py / 任意命令行** 变成：

> 开机自动启动 · 不进任务栏 · 不闪黑框 · 托盘统一管理 · 崩溃自动重启 · 退出干净收尾

单文件 `PiAgentTray.exe`（75 KB，只依赖 Windows 自带的 .NET Framework 4.x），**既能绿色免安装，也能安装/卸载**。

---

## ⬇️ 直接下载（不想自己编译的看这里）

| 平台 | 文件 | 说明 |
|---|---|---|
| **Windows 免安装** | [AutoGuard-v1.1.0-win64-portable.exe](../../releases/download/v1.1.0/AutoGuard-v1.1.0-win64-portable.exe) | 双击即用，不需要管理员权限，不写注册表，放 U 盘也能跑 |
| **Windows 安装版** | [AutoGuard-v1.1.0-win64-setup.exe](../../releases/download/v1.1.0/AutoGuard-v1.1.0-win64-setup.exe) | 会装到 `%LOCALAPPDATA%\Programs\PiAgent` 并建桌面快捷方式，注册开机自启 |

> 📦 [**查看所有版本 / Release 页面**](../../releases)

**首次运行被拦怎么办**：exe 没有代码签名，Windows SmartScreen 会提示「未知发布者」——
点「更多信息」→「仍要运行」；或右键 exe → 属性 → 底部勾「解除锁定」→ 确定。

---

## 🤖 让 AI 帮你配置（不用理解 JSON）

AutoGuard 的服务配置就是一个 JSON 文件。**你不需要看懂它** ——
把下面的提示词连同你的需求发给任意 AI（Pi / Claude / ChatGPT 都行），它会直接给你一份能用的配置。

### 第一步：复制这段给 AI

````markdown
我要给「自启守护 AutoGuard」加一个服务（Windows 托盘程序，把命令变成开机自启的后台服务）。
请帮我生成一份 services.d 配置 JSON。

【我要启动的东西】
（在这里写清楚：启动什么程序 / 哪个目录 / 需要什么参数 / 要不要开机自启 / 怎么判断它活着）

【JSON 格式规范，必须严格遵守】
{
  "id": "小写字母数字连字符，会用作日志文件名",
  "name": "列表里显示的名字",
  "kind": "npx | node | script | command 四选一",
  "package": "kind=npx 时填 npm 包名",
  "entry": "kind=node 时填 .js/.mjs 入口绝对路径",
  "path": "kind=script 时填 .bat/.ps1/.py 绝对路径",
  "command": "kind=command 时填完整命令行",
  "args": "追加到命令后面的参数",
  "workDir": "进程工作目录，支持 %USERPROFILE% 这类环境变量",
  "autostart": true,
  "startupGraceSec": 30,
  "stopTimeoutSec": 8,
  "healthUrl": "可选：HTTP 探活地址，如 http://127.0.0.1:8080/",
  "openUrl": "可选：点「打开」时跳转的地址",
  "extraLogDirs": []
}

【规则】
1. 只输出 JSON 本身，不要解释、不要 markdown 代码块标记
2. kind 只能是那四个值之一；不同 kind 只用对应的字段，其余省略
3. 路径一律用正斜杠 / ，绝对路径
4. 没有探活地址就删掉 healthUrl，不要写 null
5. id 不能有中文、空格、大写
````

### 第二步：把 AI 返回的 JSON 存成文件

路径：`%LOCALAPPDATA%\Programs\PiAgent\services.d\<你起的名字>.json`

（托盘菜单「服务」→「打开 services.d 文件夹」可以直接定位）

### 第三步：托盘里重新加载

托盘右键 → **服务** → **重新加载配置**，新服务就出现了。

### 实际例子

**你说**：*我有个 Node 脚本在 `D:/Tools/sync/main.mjs`，想开机就后台跑，崩了自动重启*

**AI 给你**：

```json
{
  "id": "sync-service",
  "name": "同步服务",
  "kind": "node",
  "entry": "D:/Tools/sync/main.mjs",
  "workDir": "D:/Tools/sync",
  "autostart": true,
  "startupGraceSec": 30,
  "stopTimeoutSec": 10
}
```

存成 `services.d\sync-service.json`，重新加载配置，完事。

> 更多现成模板见 [`服务模板.md`](服务模板.md)（node / npx / bat / ps1 / exe / 多服务 + 字段速查）。

---

## ✨ v1.1 新增：两种「不用填表单」的添加方式

| 方式 | 怎么用 | 优点 |
|---|---|---|
| **复制文件** | 把服务 JSON 存成 `services.d\任意名字.json`，菜单「重新加载配置」 | 删文件就是删服务；不污染 `config.json`；可纳入 git 版本管理 |
| **粘贴导入** | 菜单「服务」→「快速导入（粘贴 JSON）…」 → 粘贴 → 选「写入 config.json」或「存为 services.d 文件」 | 完全不开表单，不用理解 12 个字段 |

- 菜单「服务」→「打开 services.d 文件夹」可一键定位。
- 现成模板见 **`服务模板.md`**（node / npx / bat / ps1 / exe / 多服务、字段速查）。
- 来自 `services.d` 的服务在列表里是**只读**的：编辑会提示你去改文件，删除会问你是否删文件。
- 已内置 `services.d\微信桥接.json`（微信桥接服务）。

> 旧方式（「添加服务…」表单）仍然保留，不习惯 JSON 的可以继续用。

---

---

## 一、两种用法：绿色版 vs 安装版

同一个 exe，两种模式：

### 绿色版（解压即用）

```
解压 → 双击 PiAgentTray.exe → 完成
```

- 所有东西都留在解压出来的文件夹里，不写注册表、不加计划任务
- `config.json` 就在 exe 旁边，改了立刻生效
- 缺点：**不会开机自启**（每次手动双击），换目录后快捷方式失效

### 安装版（可安装 / 可卸载）

一点安装，全自动：

```
双击 PiAgentTray.exe → 菜单「工具」→「安装到系统…」
```

它会做 5 件事：

| 步骤 | 结果 |
|---|---|
| 复制程序 | `%LOCALAPPDATA%\Programs\PiAgent\`（当前用户，不需要管理员） |
| 注册开机自启 | 计划任务 `PiAgentTray`，登录后延迟 30 秒在托盘启动 |
| 开始菜单 | `开始 → PiAgent → PiAgent` |
| 桌面快捷方式 | `PiAgent.lnk` |
| 登记卸载信息 | 出现在 **设置 → 应用 → 安装的应用**，可像正常软件一样卸载 |

卸载：

```
菜单「工具」→「从系统卸载…」    ← 会问你是否保留 config.json
或：设置 → 应用 → PiAgent → 卸载
或：PiAgentTray.exe --uninstall
```

卸载会：停止托盘与全部服务 → 删计划任务 → 删快捷方式 → 删注册表登记 → 删程序目录。**config.json 可选保留**，方便重装。

> 命令行静默安装/卸载（适合批量部署）：
> ```bat
> PiAgentTray.exe --install --no-start
> PiAgentTray.exe --uninstall --yes
> ```

---

## 二、界面怎么用

### 主窗口

```
┌─────────────────────────────────────────────────────────────┐
│ 服务(S)  工具(T)  帮助(H)                                    │
├─────────────────────────────────────────────────────────────┤
│ [启动] [停止] [重启]   [添加] [编辑] [删除]   [打开] [日志]  │
├─────────────────────────────────────────────────────────────┤
│ 服务                │ 状态    │ 类型 │ 运行时长 │ PID │ 地址  │
│ Desktop Commander   │ 运行中  │ npx  │ 1h02m    │ 7160│       │
│ Pi Web              │ 运行中  │ npx  │ 1h02m    │ 6400│ :30141│
├─────────────────────────────────────────────────────────────┤
│ 共 2 个服务，运行中 2  |  配置: C:\...\config.json           │
└─────────────────────────────────────────────────────────────┘
```

- 状态颜色：🟢 运行中 / 🟡 启动中·无响应·等待重启 / 🔴 异常退出 / ⚪ 已停止 / 🔵 外部实例
- **双击某一行** = 编辑该服务
- 点右上角 **×** = 最小化到托盘，**服务继续跑**
- 真退出：菜单「服务 → 退出」或托盘右键「退出」（会先停掉所有服务）

### 托盘图标（右下角）

- 绿色 = 全部正常；黄色 = 启动中/无响应；红色 = 有服务挂了
- 鼠标悬停显示每个服务的实时状态
- **双击** = 打开主窗口
- **右键** = 每个服务一行，下面有 启动/停止/重启/打开页面；还有 全部启动、全部停止、开机自启开关、退出

---

## 三、添加更多服务（重点）

点「添加」，选类型，填最少的字段就够：

| 类型 | 你要填 | 实际执行的命令 |
|---|---|---|
| **npm 包（npx）** | 包名，如 `@agegr/pi-web` | 先找全局安装的 `node <包内bin>`；没装才回退 `npx --yes 包名@latest` |
| **node 脚本** | `.js` 入口路径 | `node "入口.js" 参数` |
| **脚本文件** | `.bat` / `.cmd` / `.ps1` / `.py` / `.exe` | `.bat,.cmd → cmd /c`、`.ps1 → powershell -File`、`.py → python`、`.js → node`，自动加无窗口 |
| **自定义命令** | 任意命令行 | 第一段是可执行文件（含空格用引号），其余是参数 |

**你原来那两个一键启动 .bat 可以直接挂进来**，不用改脚本：

```
类型：脚本文件
脚本路径：D:\PiAgent\PiWeb_一键启动_修正版.bat
```

⚠️ 但更推荐直接用「npm 包」类型填 `@agegr/pi-web` + 参数 `--no-open -p 30141` —— 少一层 cmd，日志更干净。

### 字段说明

| 字段 | 作用 |
|---|---|
| 名称 | 列表和托盘里显示的名字 |
| 参数 | 追加到命令后面的参数 |
| 工作目录 | 进程的当前目录，默认 `%USERPROFILE%`，支持 `%VAR%` |
| 探活地址 | 例如 `http://127.0.0.1:30141/`。填了就用 HTTP 判定"运行中"；留空则进程活过"启动宽限"就算运行中 |
| 打开地址 | 「打开」按钮 / 双击托盘图标跳转的地址 |
| 启动宽限(秒) | 没有探活地址时，进程活过这么久才算启动成功 |
| 开机自动运行 | 取消勾选 = 这个服务不自动起，但仍可手动启停 |

高级选项直接在 `config.json` 里改（GUI 会写回，格式不会乱）：

```jsonc
{
  "id": "my-svc",            // 日志文件名、内部标识
  "kind": "npx",
  "package": "@agegr/pi-web",
  "args": "--no-open -p 30141",
  "workDir": "%USERPROFILE%",
  "autostart": true,
  "startupGraceSec": 30,     // 无探活地址时的宽限
  "stopTimeoutSec": 8,       // 停止时等待强杀的秒数
  "healthUrl": "http://127.0.0.1:30141/",
  "openUrl": "http://127.0.0.1:30141/",
  "extraLogDirs": [],        // 程序自己的日志目录（菜单可直达）
  "env": { "FOO": "bar" }    // 额外环境变量
}
```

---

## 四、行为细节

| 场景 | 行为 |
|---|---|
| 进程异常退出 | 按 5s → 15s → 60s → 120s → 300s 退避自动重启，最多 5 次，并弹气泡 |
| HTTP 探活连续失败 4 次 | 状态变黄「无响应」，**不会**自动杀（避免误伤正在启动的服务） |
| 端口已被别的程序占用 | 标「外部实例运行中」，跳过启动，避免双开 |
| 关闭主窗口 | 最小化到托盘，服务继续跑 |
| 退出程序 | 整棵进程树（cmd → node → next）一起结束 |
| 程序自身崩溃/被强杀 | Job Object 的 KILL_ON_JOB_CLOSE 会带走全部子进程，**不会留孤儿占端口** |
| 再次双击 exe | 单实例：不会开第二个，只是把已有窗口叫出来 |

---

## 五、日志

```
%LOCALAPPDATA%\PiAgent\logs\
├─ desktop-commander-20261025.log     每个服务每天一个文件
├─ pi-web-20261025.log
└─ tray-20261025.log                   程序自己的启停/异常记录
```

- 子进程的 stdout/stderr 实时写入（stderr 行前缀 `[err]`）
- 菜单「日志」看选中服务的今日日志，「工具 → 打开日志目录」看全部
- Desktop Commander 自己有设备日志：`%USERPROFILE%\.desktop-commander-device\`

---

## 六、命令行参数

```bat
PiAgentTray.exe                      显示主窗口（已运行则唤出）
PiAgentTray.exe --tray               只进托盘（开机自启用这个）
PiAgentTray.exe --config <路径>      指定配置文件
PiAgentTray.exe --install            安装到系统
PiAgentTray.exe --install --no-start 安装但不启动
PiAgentTray.exe --uninstall          卸载（弹窗确认）
PiAgentTray.exe --uninstall --yes    静默卸载
PiAgentTray.exe --uicheck            自检界面布局，输出 _uicheck.txt
```

---

## 七、自己改代码 / 重新编译

只需要 Windows 自带的 .NET Framework 4.x，**不用装 Visual Studio / .NET SDK**：

```bat
build.bat
```

`build.bat` 会调用 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` 把 `src\*.cs` 编成 `PiAgentTray.exe`（带图标 + DPI 清单）。

```
src\
├─ Program.cs      入口 / 单实例 / 命令行参数
├─ Core.cs         配置模型、JSON 读写、命令解析（npx/node/script/exe）、Job Object
├─ Supervisor.cs   进程启停、日志泵送、HTTP 探活、退避重启
├─ Installer.cs    安装/卸载、计划任务 XML、快捷方式、注册表
├─ Ui.cs           主窗口 + 托盘菜单
└─ ServiceForm.cs  添加/编辑服务对话框
```

---

## 八、常见问题

**Q：杀毒软件报警 / 拦自启？**
火绒等对「隐藏窗口 + 登录自启」敏感。把 `%LOCALAPPDATA%\Programs\PiAgent` 和你的解压目录加进信任目录即可。本程序不联网、不做任何可疑操作，代码全在 `src\` 里可自行审阅。

**Q：Pi Web 打不开？**
菜单「日志」看 `pi-web-*.log`。常见原因：30141 被占（状态会显示"外部实例"）、首次 `npx` 下载失败（网络/代理）、Node 版本太低。

**Q：改完 config.json 没生效？**
GUI 里改会自动保存并刷新列表；手动编辑文件后点「工具 → 重新加载配置」，或重启程序。服务本身需要「重启」才会用新参数。

**Q：想让它开机就跑、不用等登录？**
当前是「登录时触发 + 延迟 30 秒」。要脱离登录运行，得改成 Windows 服务（NSSM/WinSW），但那样就没有托盘界面了 —— 对个人电脑不建议。

**Q：换了电脑 / 移动了目录？**
安装版：先「从系统卸载」→ 复制文件夹 → 再「安装到系统」（计划任务和快捷方式里存的是绝对路径，必须重装一次）。
绿色版：随便移，双击 exe 即可。

**Q：依赖的全局包怎么装/升级？**
```bat
npm i -g @agegr/pi-web@0.12.2 @wonderwhy-er/desktop-commander@0.3.1
npm i -g @agegr/pi-web@latest            :: 升级
```
升级后在托盘里「重启」对应服务即可，不用改配置。

---

## 九、附：上一代 PowerShell 版

`legacy-powershell\` 里保留了纯 PowerShell 的实现（`PiAgentTray.ps1` + `.vbs` + `Install-AutoStart.ps1`），功能等价但没有图形界面。仅作备份/回滚用，新环境请用 exe。
