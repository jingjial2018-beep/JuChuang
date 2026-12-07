# JNest Pull Request 测试包说明

## 当前测试包｜PR #88 微信通知与锁屏界面

在 Windows x64 退出当前 JNest，把 SelfContained ZIP 解压到单独目录，再运行其中的 `JNest.exe`。建议接入两个微信账号和一个 WhatsApp，先等侧栏完成首次未读同步。

1. **微信角标归属**。微信左侧聊天入口没有总数字、聊天列表仍有角标时，切换账号或最小化 JNest，确认列表角标不会触发系统通知。只有一个账号收到新消息时，确认弹窗显示该账号。
2. **未读确认**。先保留一组已存在的未读，再切换前后台、最小化和恢复，观察数字是否误跳、重复弹窗。读完后再收到一条消息，确认会产生新通知。
3. **WhatsApp 后台漏报**。最小化后切到别的应用，再给 WhatsApp 发一条新消息。观察角标和 Toast 能否在后台出现。随后重复测试 JNest 隐藏到系统托盘的状态。
4. **提示音**。分别开关 JNest 的提示音和 Windows Toast，确认关闭提示音后仍能看到设置允许的弹窗。开启两项后，同一条消息预期只响一次。在勿扰时段也检查静音。
5. **通知定位账号**。点击前先确认通知显示的账号，再从后台、冷启动或锁定状态点击通知。启动或解锁后应打开同一账号。锁定等待期间若同一微信进程换号，旧通知不应选中另一个账号。
6. **密码设置弹窗**。分别打开设置和修改密码，检查输入框宽度、按钮对齐和错误文案。验证至少 6 位、不一致和修改旧密码的流程。
7. **锁屏提交**。检查框内右箭头、两行提示位置和错误文案，分别点击箭头和按 Enter 解锁。再用 Tab 移到箭头，确认键盘能激活。建议分别以 100% 和 200% 缩放冷启动检查布局。
8. **退出确认**。让其他应用处于前台，分别在 JNest 最小化和隐藏到系统托盘时，右键托盘图标点「退出」。确认选择框出现在前面。连续点击「退出」仍只有一个确认框。点确认框右上角的 ×，确认 JNest 和客户端继续运行。重新打开确认框，验证「仅退出 JNest」会还原客户端独立窗口并让它们继续运行。「全部退出」会结束当前管理的客户端，适合在这些客户端可以退出时验证。

测试版继续采用未读角标判断和 10 秒的同账号 Toast 合并间隔。微信身份尚未确认时，点击通知会打开 JNest，具体账号的定位需要匹配已验证的身份。

---

## 历史测试包：PR #84 / v2.0.5-preview-pr84

本包来自 PR #84 分支 `fix/sidebar-frame-statusbar-date`，基线为正式版 `stable` v2.0.4（`c373e76`）。这是 **Windows x64 实机验收包**，不是正式版。

### 本次改动

1. **状态栏日期**：最右侧只显示「11月30日 星期一」格式；不显示年份、秒级时间；星期使用全称。字号 13，颜色与左下状态信息一致。
2. **侧栏收起尺寸**：展开时外框 1285 × 842 DIP；收起时外框目标宽度 1165 DIP、高度保持 842 DIP，右边缘锚定；展开后恢复收起前的窗口几何。仅侧栏按钮切换路径调整外框，最大化/还原路径不应额外改动外框。
3. **分隔符**：指定的窗口计数和隐私声明使用粗圆点 `•`；侧栏标题和账号状态中的间隔号保持不变。
4. **微信版本位置**：账号卡片不再重复显示客户端版本；展开侧栏底部显示「本机微信版本：v4.2.0.13」，无法识别时显示「本机微信版本：未检测到」；收起侧栏时该行隐藏。窗口计数行保持原位。

### 实机验收步骤

请先将测试包解压到独立目录，不覆盖正式版安装目录。建议先使用自包含版。

1. **启动与基础布局**：Windows 11 x64 分别在 100% 和 200% 缩放下冷启动。确认默认窗口、侧栏和状态栏布局正常。
2. **微信版本识别**：启动至少一个本机微信客户端，确认侧栏底部显示真实客户端版本；关闭微信或无法识别时显示「本机微信版本：未检测到」。增加第二个微信实例时版本行仍只显示一条，不应在每张账号卡片重复出现。
3. **侧栏展开/收起**：反复切换侧栏，确认收起时底部版本行隐藏、窗口计数不消失；外框宽度按要求收窄，右边缘保持锚定；再次展开后外框恢复。收起状态下手动调整窗口尺寸后再展开，确认没有尺寸跳变。
4. **最大化/还原**：分别在侧栏展开和收起状态下最大化、还原，确认不发生额外的外框缩放或位置跳变，侧栏状态按既定行为恢复。
5. **状态栏**：确认右侧只显示完整星期格式「M月d日 星期X」，无年份、无时间；字号、颜色与左下信息一致。
6. **分隔符**：确认窗口计数与隐私声明使用粗圆点；侧栏标题「账号与窗口 · N」及账号卡状态文案不被改动。
7. **窗口托管回归**：使用两个微信和一个 WhatsApp，检查发现、接入、切换、弹出、重新嵌入、输入焦点、未读角标、通知、锁定/解锁及退出流程。
8. **最小化与前台焦点**：分别在 JNest 最小化时切换微信/WhatsApp 前台窗口，再从任务栏或 Toast 恢复 JNest。记录焦点是否落在预期窗口、有无不必要的前台抢占。若复现“最小化时前台窗口焦点”异常，请在同一设备的 stable v2.0.4 上对照；若基线同样出现，记录为既有问题，不归因于 PR #84。
9. **DPI**：100% 与 200% 均完成基础验收；重点留意侧栏底部文字裁切、头像区域挤压、微信窗口边界及输入焦点。
10. **About 页面**：确认产品介绍和「本地运行与隐私」正文与本次批准文案一致；窗口保持 540 × 424 DIP，Logo、标题、字体、字号、颜色、间距、品牌信息区分隔线、Windows 版本信息和确定按钮样式不变。确认正文完整显示，不与底部信息重叠或被裁切。
11. **微信版本行**：确认格式为「本机微信版本：v4.2.0.13」，未识别时为「本机微信版本：未检测到」；版本号只出现一个 v。
12. **版本行分隔线**：确认微信版本行上方的横线已去除；下方窗口发现/接入计数行及粗圆点分隔符保持原样。
13. **About 内容与布局**：确认完整产品介绍、隐私说明显示正确；窗口固定 540 × 424 DIP，现有 Logo、标题、字体、字号、颜色、边距和底部按钮不变；正文完整显示，不覆盖 Windows 版本信息。


### 自动检查结果

本次 PR 对应的 Windows GitHub Actions 已通过：
- PR Build Check：Release 编译、BadgeProbe、ArchitectureProbe、RegressionProbe、设置字体检查。
- JNest PR test package (no release)：两种 Windows x64 包构建、输出模式检查、ZIP 与 SHA-256。
- Stable baseline guard：正式版基线与发布安全策略检查。

自动检查不能替代 Windows 实机验收，尤其不能替代微信/WhatsApp 原生窗口交互和前台焦点测试。

### 下载方式

1. 打开 [PR #84](https://github.com/jingjial2018-beep/JuChuang/pull/84) 的 Checks。
2. 进入 **JNest PR test package (no release)** 对应运行记录。
3. 在 Artifacts 下载 `JNest-v2.0.5-preview-pr84`。
4. 压缩包内含 FrameworkDependent 与 SelfContained 两种 Windows x64 ZIP、此测试说明及 SHA-256 校验文件。
5. FrameworkDependent 版需要 .NET 10 Desktop Runtime x64；SelfContained 版无需单独安装 .NET Runtime。

### 发布限制

- PR #84 必须保持 Draft。
- 不合并到 `stable`，不创建 Tag，不创建正式 Release，不覆盖正式版安装包。
- 只有用户完成实机验收并明确通知后，才讨论后续正式发布。

---

> 以下为历史候选版本的测试记录，仅供追溯；与当前 PR #84 的验收口径不一致时，以本文件顶部「当前测试包：PR #84 / v2.0.5-preview-pr84」为准。

## v2.0.3-beta.1 — 开机自启后第二个微信启动验收

1. 记录 Windows、微信和 JNest 版本，以及当前缩放比例。JNest 与微信均设置为开机自启；完全重启 Windows 后，等第一个微信登录或主窗口稳定，再点击“添加微信”。
2. 在 100% 与 200% 缩放各重复至少 5 次，记录点击时刻、第二个登录页可见时刻、是否出现双开失败、JNest 其他控件能否响应。两种 x64 测试包各完成至少一次。
3. 验证两个微信窗口各自的登录、输入、切换、弹出与重新接入，确认没有认错账号或关闭原有微信。普通首次启动微信也要成功。
4. 在 `%LOCALAPPDATA%\JuChuang\logs\diagnostics-YYYYMMDD.log` 查找同一 `wechat-launch attempt=` 的记录，比较 `click`、`baseline-captured`、`mutex-ready`、`process-created`、`window-enumerated` 和 `window-claimed` 的 `elapsedMs`。先判断延迟发生在创建进程前还是微信进程启动后。
5. 与 v2.0.2 在相同机器、相同微信版本下的点击到登录页时间对照。如双开失败、耗时没有改善或诊断中出现 `mutex-bypass-failed` / `mutex-bypass-restore-failed`，请在 PR 附上脱敏日志与复现步骤；不要合入正式版。
6. 双微信加 WhatsApp 保持运行，反复切换前后台账号并触发微信的独立弹窗；检查弹窗隐藏和恢复、未读角标与通知、输入焦点、弹出与“全部接入”、锁定与解锁。日志中若有 `host-native-slow`，记录对应操作与进程；无实测阻塞点时不改变原生窗口调用规则。
7. 核对诊断日志仍按 10 MB 单文件、50 MB 总量、7 天保留且不含昵称、聊天内容或程序路径。普通运行不应出现详细弹窗追踪文本，只有主动设置 `JNEST_DIAGNOSTIC_DETAIL=1` 才会输出。

这份说明用于 GitHub Actions 的 **JNest PR test package (no release)** 预览构建。此压缩包仅供测试，不是正式 Release，不代表兼容性与安全性已经人工验收。

## 下载与运行

1. 在 GitHub 对应 Pull Request 的 **Checks** 中打开 **JNest PR test package (no release)**；也可以打开 Actions 中相应运行记录。
2. 下载 **Artifacts** 下名称为 `JNest-v...-preview-...` 的构建产物（内含 FrameworkDependent 和 SelfContained 两个 ZIP；PR 检查与 maintenance 分支 push 的命名后缀不同）。
3. 优先选择 SelfContained 自包含版；FrameworkDependent 版需要系统已安装 **.NET 10 Desktop Runtime x64**。
4. 将测试包解压到独立目录，勿覆盖正在使用的正式版本；运行 `JNest.exe`。
5. 测试完毕后退出测试版；正式版仍应从 GitHub [Releases](https://github.com/jingjial2018-beep/JuChuang/releases/latest) 获取。

## 手动回归关注项

- 微信 4.x 与 WhatsApp 窗口发现、接入、弹出、恢复和输入焦点。
- 账号选择、拖动排序、右键不误切换、昵称头像与未读角标。
- 设置、Toast、托盘、任务栏以及通知免打扰。
- 密码锁定、解锁与锁定状态下的退出；完整退出并重启后，旧会话密码及锁定状态不得沿用。
- 常规 DPI 和多显示器下的窗口尺寸、模态对话框与原生客户端交互。
- 测试软件退出是否按所选模式处理客户端进程。

自动编译与 ArchitectureProbe / BadgeProbe 通过**不能替代**原生微信／WhatsApp 的 Windows 实机验收。若测试失败，在对应 PR 中记录测试环境、复现步骤和已遮挡个人内容的截图。

## 完整性与安全

ZIP 同目录的 `SHA256SUMS.txt` 包含两种测试包的 SHA-256。请对下载的 ZIP 计算哈希后与该文件比对。

测试包未经商业代码签名，Windows SmartScreen 可能提示；请核实仓库来源，不要盲目忽略系统警告。JNest 可能在本地读取微信账号元数据，详细边界请看仓库 [README](../README.md)。

**禁止**把本测试 Artifact 重新上传为正式 GitHub Release，也不要覆盖已发布的正式版 Tag 或安装包。


## v2.0.0 后续维护候选验收

> 说明：以下是 v2.0.0 后续历史维护候选的记录。当前 v2.0.3-beta.1 的启动延迟验收口径以上述专节为准；运行中 DPI 切换不在当前范围。

以下项目逐项记录 Windows 版本、微信和 WhatsApp 版本、显示器分辨率与缩放、构建提交、操作步骤、预期和实际结果。测试截图先遮挡账号及聊天内容。自动探针通过后仍须完成对应实机项；不通过不得合并或发布。

1. **.NET 10 / 两种 x64 包：** Release 编译、ArchitectureProbe、BadgeProbe、RegressionProbe 和设置字体检查全部通过；分别运行 FrameworkDependent（安装 .NET 10 Desktop Runtime x64）与 SelfContained 包。启动、WPF 对话框、Win32 托管、Toast 点击恢复均正常。
2. **临时资料安全：** 确认 `%LOCALAPPDATA%\JuChuang\tmp\profile` ACL 仅允许当前用户与 SYSTEM。人为制造目录权限设置失败时，资料读取应失败且不得创建明文副本。正常退出后无当前进程副本；强制结束后重启清理残留。
3. **资料容错：** 依次模拟无昵称、无头像、数据库不可读、密钥不确定和进程重启；不能把另一账号的昵称、头像、缓存或提醒绑定到当前窗口。恢复数据后应重新解析。
4. **角标性能与准确性：** 在前台、后台各运行 10 分钟，记录 CPU 峰值、内存和截图失败次数。验证微信数字、红点、清除确认、WhatsApp 聊天角标与通话角标；首次同步和数字未增长不得新增提醒。
5. **窗口与退出：** 分别测试“全部退出”“仅退出 JNest”、单客户端退出超时、托盘恢复、最小化、锁屏状态、异常关闭；微信与 WhatsApp 的 PID/HWND 不得错绑，未确认的进程退出不能显示为已完成。
6. **固定 150%：** 冷启动两个已登录微信，验证登录窗口、聊天主窗口、最大化/还原与 WhatsApp。无异常时不调整现有固定 DPI 托管算法。
7. **混合 DPI：** 两台显示器采用不同缩放，窗口在两屏之间移动、最小化、托盘恢复、弹出与重新接入；记录边框、灰带、点击坐标和模态窗口位置。
8. **运行中 DPI 改变：** 确认不弹出重启提示，也不新增 DPI 状态文字；记录窗口边框、裁剪和点击位置的实际表现。本候选不承诺实时原生窗口重排。
9. **长时间 Windows 锁屏恢复：** 固定 200% 缩放、两个已登录微信，分别以前台和后台微信锁屏过夜。解锁后检查内容边缘与输入；将异常微信弹出，确认桌面及任务栏可找到原生窗口；重新接入后确认有画面，再选择“仅退出 JNest”确认微信仍可独立显示。记录 PID、HWND、锁屏时长、每一步的实际结果与 `host-*` 诊断事件。

## 工程与发布评估

- 现有 Toast 使用 `Microsoft.Toolkit.Uwp.Notifications` 7.1.3；本候选保持现有激活和提醒规则。微软现推荐 WPF 使用 Windows App SDK 的 `AppNotificationManager`，迁移会触及注册和点击激活路径，应单独开发并做真实桌面回归（[官方说明](https://learn.microsoft.com/windows/apps/develop/notifications/)）。
- Windows 代码签名需要项目正式发布身份、可信证书及签名密钥保管方案；在这些条件确定前不修改发布工作流，不给预览包添加无效签名。
- `MainWindow` 已按通知、角标、锁屏、退出等职责拆为 partial 文件。本轮未发现必须再拆类才能安全修复的依赖，暂不重构窗口托管主路径。


## v2.0.2-beta.1 Stage A — 角标截图与异常隔离验收

本节适用于 `v2.0.2-beta.1` 维护测试包。请先记录 Windows 版本、JNest 构建提交、微信/WhatsApp 版本、显示器分辨率与缩放。

1. **基础运行：** 使用两个微信账号和一个 WhatsApp 启动 JNest。确认三个窗口均可正常接入、切换、弹出与重新接入；锁屏、托盘和任务栏行为不变。
2. **正常未读提醒：** 分别验证微信数字角标、红点、WhatsApp 聊天角标。新增未读仍按现有规则提醒；角标消失仍需连续两次确认；截图不可用不得被当成“无未读”。
3. **无响应隔离：** 若能安全复现某个客户端进入 Windows “未响应（Not Responding）”状态，观察 JNest 主界面是否仍可操作、其他账号是否仍可切换。无响应客户端已有的数字/红点不得因截图超时而清零。不要为了测试而结束其他账号进程。
4. **恢复重试：** 客户端恢复响应后，等待原生截图任务结束及冷却时间到期，确认角标扫描能够恢复。不要要求立即重试：超时后有 15 秒冷却；若原生调用仍未结束，同一 HWND/PID 不会启动第二个截图任务。
5. **异常日志：** 如发生无响应或截图超时，检查 `%LOCALAPPDATA%\JuChuang\logs\diagnostics-YYYYMMDD.log`，留意 `badge-window-hung`、`badge-capture-timeout` 和 `badge-scan-unavailable`。分享日志前请遮挡个人路径及账号相关内容。
6. **DPI 冷启动：** 分别在 Windows 100% 和 200% 缩放下完全退出 JNest 后重新启动，检查窗口托管、账号切换、角标和 WhatsApp 显示。运行中切换 DPI 不属于本次验收范围。

**判定标准：** 一个客户端截图异常不能清除其现有未读状态、不能使 JNest 主界面卡死，也不能造成同一 HWND/PID 的重复截图任务；其他客户端的托管和通知规则保持不变。

**软超时说明：** 3 秒只限制 JNest 等待截图结果的时间，不能终止已进入 Win32 的 `PrintWindow` 调用。若原生调用永久不返回，该窗口会保持 in-flight 状态，直到该工作线程实际结束；真正硬终止需要独立辅助进程，不属于 beta.1。


## v2.0.2-beta.2 Stage B — graceful exit and Kill fallback

1. **Single-client exit:** select one expendable WeChat or WhatsApp client, confirm exit, and verify that JNest first requests normal window close. The account entry is removed only after process exit is confirmed.
2. **All-client exit:** with two WeChat accounts and one WhatsApp instance connected, choose “全部退出”. All unique client PIDs should receive the graceful-close request without one client serially blocking the others. JNest closes only after all target processes are confirmed exited.
3. **Grace period and fallback:** a client that remains alive after the 2.5-second grace period may be force-terminated. Use a disposable session and save any work first; do not test forced termination with unsaved content.
4. **Identity protection:** before graceful close and again before Kill, the process PID and start time must match the captured process generation. If the original HWND still exists, it must still belong to that PID. A changed/reused HWND or PID must block Kill.
5. **Unconfirmed result:** if a request or process-exit confirmation times out, JNest must not show success or remove the account entry. Automatic scanning may reconcile the entry later.
6. **Status bar:** confirm the bottom display reads Chinese month/day and weekday, then “#” and 24-hour HH:mm (no seconds). The 32-DIP status bar height and its other controls remain unchanged.

**判定标准：** graceful close is always attempted first; Kill is only a fallback after the bounded grace period and a fresh identity check. No unrelated process tree is terminated, and no unconfirmed exit is reported as successful. Stage A's accepted two-WeChat/one-WhatsApp behavior and 100%/200% cold-start DPI behavior must remain unchanged.


## v2.0.2-beta.3 Stage C+D — security and monitoring

**Use a separate installation directory and avoid production accounts/data
for destructive security testing.** Retain the Stage B exit checks.

1. With two WeChat accounts plus one WhatsApp, verify metadata and avatars
   remain correct, including after restarting one client. The SQLCipher scratch
   directory must have protected permissions limited to the current user and SYSTEM.
   No decrypted database must remain after normal completed reads.
2. Run a second JNest instance in the *same Windows user session*: it should
   activate the first instance. Windows Toast click-to-account should still work.
   Do not send test commands from an untrusted or another-user session.
3. If a peer connects to the pipe but sends nothing, it must not permanently
   block later activation requests. The 3-second deadline should free the reader.
4. Exercise login-to-main, HWND recreation, maximize/restore, hide/show, and
   account switching. Client discovery must remain correct after many short-lived
   unrelated desktop processes.
5. Repeatedly open and close nested modal dialogs, including the password
   confirmation flow, and verify mouse clicks in unrelated applications still
   work. Check that no modal guard traps input after closing JNest.
6. Run with diagnostics enabled for targeted observation; verify 10-MB
   rotation/50-MB total/7-day retention behavior. Identical exceptions within
   30 seconds should not flood the files; distinct failures should still log.
7. Verify 100% and 200% cold starts independently. Runtime DPI switching
   remains out of scope.

**Stop conditions:** inability to read the user's own profile database due to
ACL failure, any unexpected access by another Windows user, incorrect account
binding, a stuck activation pipe, or mouse input blocked outside the hosted
modal context. Do not merge pending an investigation.


## v2.0.2-beta.4 — consolidated remediation preview

Preview only, stacked on the Stage C+D beta.3 branch. Never merge to stable
without real-device acceptance.

1. Confirm 100%/200% cold-start hosting of two WeChat + one WhatsApp,
   including badge updates, notification, lock/unlock, modal dialogs,
   pop-out/reattach and client exit.
2. Exercise repeated WinEvent location bursts while resizing/restoring
   hosted windows. Trailing 200-ms rechecks must not cause excess movement
   or block input in unrelated applications.
3. Confirm WeChat nickname and avatar recognition remains automatic. Verify
   manual labels and previously confirmed identities survive restart, and
   profile-read failures do not expose another account's identity.
4. Launch with `JNEST_DIAGNOSTIC_DETAIL=1`. Change DPI 200→100→200 and
   examine `host-dpi-snapshot` (host/client DPI, window/frame/host/region
   rectangles and cached insets). Read-only observations are the default;
   they do **not** imply runtime DPI compatibility.
5. Expert-only: `JNEST_EXPERIMENTAL_DPI_RECALIBRATION=1` enables guarded
   selected-window insets remeasurement. Stop on any new clipping or focus
   regression and relaunch without this variable. This is not the
   production acceptance path.
6. Confirm Windows Build Check, ArchitectureProbe, BadgeProbe,
   RegressionProbe, typography validation and both x64 ZIP modes.

## v2.0.2 formal-candidate corrections

1. At the bottom of JNest, verify `10月31日  周六  15:56:00`-style spacing,
   no dot, hash or dividing line, matching typography, updating seconds and
   unchanged 32-DIP bar height.
2. With an embedded WeChat and WhatsApp, click the corresponding account ×
   separately and verify the confirmation and process-generation-checked exit.
   Record graceful close and fallback results; use a disposable session for
   any forced termination test.
3. Pop out another client, then click its account ×. Confirm its native window
   and process remain running, its JNest card disappears, background scans do
   not recreate the card, and “全部接入” restores the same running client.
4. Confirm automatic WeChat nickname/avatar recognition without a settings
   switch. Check that manual names and existing privacy protections remain.
5. Open both set-password and change-password dialogs. Verify tighter top and
   bottom spacing, no blank error row, unchanged password field and button
   sizes, and an error message that appears for invalid input and collapses
   again after correction. Verify password creation, change and unlock.

The official `stable` baseline remains unchanged.

## v2.0.3-beta.2 — WeChat unread-badge regression test

This preview is stacked on v2.0.3-beta.1 (PR #70); do not overwrite v2.0.2 stable.
Only the WeChat badge candidate selection and opt-in numeric diagnostics change.
All prior Toast, nickname/avatar, window hosting and WeChat launch behavior remain.

1. Extract to a separate folder. With two WeChat 4.2.0.12 accounts, cold-start
   first at 100% display scaling, then separately at 200% display scaling.
2. Optional diagnostic mode from PowerShell in the extracted folder:
   `$env:JNEST_BADGE_DIAGNOSTIC='1'; .\JNest.exe`
3. With a WeChat navigation total of 16 and a nearby chat-list badge of 15,
   keep unread counts unchanged for at least 45 seconds. JNest must stay at 16;
   no new-notification alerts should be generated without actual new messages.
4. Inspect %LOCALAPPDATA%\JuChuang\logs\diagnostics-YYYYMMDD.log for
   badge-ocr-change events. Only numeric counts/rectangles and OCR confidence
   are logged; do not send message contents or unredacted account metadata.
5. Send an actual new unread message with JNest minimized. Confirm the total
   increases correctly, and the existing Toast, sound and flash rules work.
6. Also verify WhatsApp badges, window reattach, nickname/avatar and lock.
   Dynamic DPI switching is intentionally unsupported.
7. Remove JNEST_BADGE_DIAGNOSTIC after testing.

Do not merge this preview or issue a stable Release before real-device acceptance.
