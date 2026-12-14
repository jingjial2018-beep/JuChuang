<p align="center">
  <img src="Assets/app-logo.png" width="80" alt="JNest 图标">
</p>

<h1 align="center">JNest · 聚窗</h1>

<p align="center">Windows 11 本地微信 4.x 与 WhatsApp 多账号窗口管理工具</p>

<p align="center">
  <a href="https://github.com/jingjial2018-beep/JuChuang/releases/latest">下载最新版（v2.0.8）</a> ·
  <a href="https://github.com/jingjial2018-beep/JuChuang/releases">历史版本</a> ·
  <a href="#从源码构建">从源码构建</a>
</p>

![JNest 主界面总览，账号与聊天列表已模糊处理](docs/images/jnest-window-overview.png)

JNest 是面向 **Windows 11 x64** 的开源桌面工具，用于在本机统一接入与管理多个微信 4.x 和 WhatsApp 桌面窗口，支持账号快速切换、原生窗口恢复、未读消息提醒与工作区临时锁定。所有登录、聊天与消息收发均在原生客户端内完成。

## 核心特性

- **无缝窗口融合**：采用三层解耦镂空外壳托管已登录客户端，消除 Windows 11 嵌入窗口的悬浮阴影感，并保持任务栏图标行为与原生窗口一致。
- **多账号统一管理**：自动扫描并接入本机已运行的微信 4.x 与 WhatsApp 窗口，支持在左侧列表切换、拖拽排序、折叠侧栏，以及随时弹出恢复为独立窗口或重新接入。
- **本地未读提醒**：微信基于导航栏确切未读数字触发提醒、角标与任务栏闪烁（避免朋友圈/通讯录红点误报），前台查看时自动静音免闪；支持 Windows Toast 通知、提示音与免打扰时段。
- **工作区临时锁定**：支持一键临时锁定 JNest 界面，密码仅保存在当前进程内存中、退出后自动清除；锁屏期间已接入的客户端继续在后台运行。
- **日常效率设置**：支持开机自启、关闭隐藏到系统托盘、自定义免打扰时段，设置即时生效并自动保存。

<details>
<summary>查看更多界面截图（右上角功能菜单 / 临时锁屏页）</summary>

<p><strong>右上角菜单入口</strong>（添加微信、添加 WhatsApp、弹出窗口、全部接入、扫描客户端、锁定与设置）：</p>

![JNest 右上角功能菜单，账号与聊天列表已模糊处理](docs/images/jnest-menu-overview.png)

<p><strong>临时锁屏界面</strong>：</p>

![JNest 临时锁屏界面](docs/images/jnest-lock-screen.png)

</details>

## 下载与使用

前往 [最新正式版](https://github.com/jingjial2018-beep/JuChuang/releases/latest) 下载 Windows x64 压缩包（SHA-256 校验值见对应版本发布说明）：

| 发布包 | 适用场景 |
| --- | --- |
| `JNest-v2.0.8-SelfContained-win-x64.zip` | 自带 .NET 运行时，解压即用（推荐大多数用户） |
| `JNest-v2.0.8-FrameworkDependent-win-x64.zip` | 体积更小，需本机已安装 .NET 10 Desktop Runtime x64 |

### 快速上手

1. 解压压缩包并运行 `JNest.exe`。
2. 打开本机微信 4.x 或 WhatsApp 桌面客户端，JNest 会自动扫描并接入主窗口。
3. 点击右上角 **三横线菜单（`≡`）** 可随时执行 **添加微信、添加 WhatsApp、弹出窗口、全部接入、扫描客户端、锁定 JNest、设置** 等操作。
4. 通过左侧账号列表切换窗口；如需恢复独立窗口，可通过菜单弹出，或在退出 JNest 时选择 **仅退出 JNest**。

> **权限与首次运行提示**：建议 JNest 与客户端均以普通用户权限运行（若客户端以管理员身份运行，跨进程窗口操作也会要求相同权限）。开源发布包暂未购买商业代码签名，首次启动如遇 Windows SmartScreen 提示，请核对发布来源与 SHA-256 校验值。

## 隐私与安全承诺

JNest 完全在本地运行：**不修改原生客户端、不注入 DLL、不 Hook 聊天 API、不读取聊天正文，也不会将聊天记录或联系人信息上传或同步到云端。**

<details>
<summary>展开查看隐私边界与本地实现细节</summary>

- **未读角标识别**：仅在内存中截取客户端窗口导航栏的角标区域用于识别未读状态，截图不写入磁盘，不解析消息正文或会话数据库。客户端界面改版、硬件加速或远程桌面环境可能影响识别。
- **微信昵称与头像识别**：为在左侧列表区分多开账号，程序会将微信进程与本机账号目录匹配，通过 `PROCESS_VM_READ` 只读获取 `contact.db` 的 SQLCipher 密钥，解密临时副本并仅查询当前账号本人资料行。密钥仅驻留内存并在使用后清零；临时副本存放于受当前用户与 SYSTEM ACL 保护的 `%LOCALAPPDATA%\JuChuang\tmp\profile`，读取完成后立即删除（异常退出时由后续启动自动清理）。程序不查询消息、会话或朋友圈数据库，不通过网络下载头像；识别失败时自动回退为通用名称与默认图标，不影响窗口管理。
- **窗口托管边界**：微信图片、视频、文件预览和内置网页等辅助窗口不会被当作账号主窗口接入。工作区临时锁仅保护 JNest 界面，不会锁定客户端进程本身。

</details>

## 系统要求与已知限制

- **系统环境**：Windows 11 x64，本机需已安装微信 4.x 或 WhatsApp Windows 桌面客户端。
- **DPI 缩放**：已完成 100% 与 200% 固定缩放比例下的冷启动验证；运行期间动态切换系统显示缩放比例可能导致窗口边缘错位，重启 JNest 即可恢复。
- **客户端兼容性**：微信或 WhatsApp 后续大版本更新可能调整窗口结构或角标样式，影响接入与未读识别。
- **免责声明**：JNest 为独立开源项目，与腾讯、微信、WhatsApp 或 Meta 无任何官方关联。

## 从源码构建

需要 Windows 11 x64 与 **.NET 10 SDK**。仓库默认开发基线为 [`stable`](https://github.com/jingjial2018-beep/JuChuang/tree/stable)，开发与发布规范见 [AGENTS.md](AGENTS.md) 与 [docs/RELEASE_PROCESS.md](docs/RELEASE_PROCESS.md)。

```powershell
# 编译 Release 版本
dotnet build .\JuChuang.csproj -c Release -p:Platform=x64

# 运行全部回归探针与规范检查
dotnet run --project .\Tests\ArchitectureProbe\JuChuang.ArchitectureProbe.csproj -c Release
dotnet run --project .\Tests\BadgeProbe\JuChuang.BadgeProbe.csproj -c Release
dotnet run --project .\Tests\RegressionProbe\JuChuang.RegressionProbe.csproj -c Release
.\Tests\ValidateSettingsTypography.ps1
.\Tests\ValidateReleaseWorkflowPolicy.ps1
```

使用界面预览模式（不扫描或接管本地客户端）：

```powershell
dotnet run --project .\JuChuang.csproj -- --preview
```

更多版本历史请查看 [GitHub Releases](https://github.com/jingjial2018-beep/JuChuang/releases) 与 [RELEASE_NOTES.md](RELEASE_NOTES.md)。

## 许可证

Copyright 2026 JINGJIA LI。本项目基于 [Apache License 2.0](LICENSE) 开源，第三方声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。使用时请遵守各客户端服务条款与当地法律法规。
