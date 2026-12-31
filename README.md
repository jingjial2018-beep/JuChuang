<div align="center">

<img src="Assets/app-logo.png" width="88" height="88" alt="JNest 聚窗 Logo" />

# JNest · 聚窗

Windows 11 x64 原生微信 4.x & WhatsApp 多开窗口管理器 · 单层真嵌入无标题栏融合 · 零注入本地多账号聚合

<p>
  <a href="https://github.com/jingjial2018-beep/JuChuang/releases/latest"><img src="https://img.shields.io/github/v/release/jingjial2018-beep/JuChuang?style=flat-square&label=Release&color=2563eb" alt="Latest Release" /></a>
  <a href="https://github.com/jingjial2018-beep/JuChuang/releases"><img src="https://img.shields.io/github/downloads/jingjial2018-beep/JuChuang/total?style=flat-square&label=Downloads&color=059669" alt="Total Downloads" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?style=flat-square" alt="Platform: Windows 11 x64" />
  <img src="https://img.shields.io/badge/Tech-C%23%20%C2%B7%20WPF%20%C2%B7%20Win32-512BD4?style=flat-square" alt="Tech: C# · WPF · Win32" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-Apache%202.0-64748b?style=flat-square" alt="License: Apache 2.0" /></a>
</p>

<p>
  <a href="https://github.com/jingjial2018-beep/JuChuang/releases/latest"><strong>最新正式版下载（v2.1.2）</strong></a>
  &nbsp;·&nbsp;
  <a href="https://github.com/jingjial2018-beep/JuChuang/releases">历史版本与更新日志</a>
  &nbsp;·&nbsp;
  <a href="https://github.com/jingjial2018-beep/JuChuang/issues">问题反馈与建议</a>
  &nbsp;·&nbsp;
  <a href="#从源码构建">从源码构建</a>
</p>

</div>

---

## 界面预览

<div align="center">
  <img src="docs/images/jnest-window-overview.png" alt="JNest 聚窗主界面：Windows 11 微信 4.x 与 WhatsApp 多账号窗口管理（账号与聊天列表已脱敏）" width="900" />
  <br />
  <sub>单层真嵌入无标题栏融合布局（左侧统一账号栏 + 右侧原生微信 4.x / WhatsApp 窗口，保留 Windows 11 原生圆角与系统动画）</sub>
</div>

<details>
<summary>查看更多界面截图（WhatsApp 桌面端融合 / 工作区临时锁屏）</summary>

<p><strong>WhatsApp Desktop 融合视图</strong>（支持顶部空白栏直接拖动窗口与双击最大化）：</p>

![JNest WhatsApp 融合界面，联系人与聊天记录已脱敏](docs/images/jnest-whatsapp-overview.png)

<p><strong>工作区临时锁屏界面</strong>（一键锁定界面，已接入客户端继续后台运行）：</p>

![JNest 工作区临时锁屏界面](docs/images/jnest-lock-screen.png)

</details>

## 核心特性

| 界面与原生窗口管理 | 未读提醒、隐私锁屏与日常效率 |
| :--- | :--- |
| **真 `SetParent` 单层融合与 Win11 原生圆角**<br />采用 Win32 `SetParent` + `WS_CHILD` 单层嵌入式承载，彻底消除双重标题栏与悬浮套壳感；自动补偿微信 4.x 非客户区边距实现零白缝贴合，完整保留 Windows 11 原生 DWM 圆角、任务栏实时缩略图预览与系统原生最小化 / 最大化过渡动画。 | **精准本地未读提醒与原生 Windows Toast**<br />微信基于导航栏确切未读数字触发侧栏角标与任务栏闪烁（过滤朋友圈、通讯录等红点误报），前台查看时自动静音免闪；后台收到新消息时弹出原生 Windows Toast（显示账号名、平台与未读数，点击直达对应账号），支持提示音与免打扰时段。 |
| **微信 4.x & WhatsApp 多账号统一管理**<br />自动扫描并接入本机已运行的微信 4.x 多开窗口与 WhatsApp Desktop 窗口；支持拖拽排序、一键置顶 / 取消置顶、微信「设置 / 聊天文件 / 图片查看器」独立弹窗自动居中、WhatsApp 顶部整条拖动与完整输入焦点，随时弹出恢复为独立窗口。 | **工作区临时锁与轻量本地工具**<br />支持一键临时锁定 JNest 界面，密码仅保存在当前进程内存中、退出后自动清零，锁屏期间已接入的客户端继续在后台正常运行；内置开机自启、关闭最小化到系统托盘、安全退出选择（仅退出 JNest 并恢复全部窗口 / 全部退出）。 |

## 下载与快速上手

前往 [GitHub Releases 最新正式版](https://github.com/jingjial2018-beep/JuChuang/releases/latest) 下载 Windows 11 x64 压缩包（SHA-256 校验值见对应版本发布说明）：

| 发布包 | 适用场景 |
| --- | --- |
| `JNest-v2.1.2-SelfContained-win-x64.zip` | 自带 .NET 运行时，绿色便携解压即用（推荐大多数用户） |
| `JNest-v2.1.2-FrameworkDependent-win-x64.zip` | 体积更小，需本机已安装 .NET 10 Desktop Runtime x64 |

### 使用步骤

1. 解压压缩包并运行 `JNest.exe`。
2. 打开本机微信 4.x 或 WhatsApp 桌面客户端，JNest 会自动扫描并接入主窗口。
3. 点击侧栏右上角 **三横线菜单（`≡`）** 可随时执行 **添加微信、添加 WhatsApp、弹出窗口、全部接入、扫描客户端、锁定 JNest、设置** 等操作。
4. 通过左侧账号列表快速切换窗口（支持拖拽调整顺序）；如需恢复独立窗口，可通过菜单弹出，或在退出 JNest 时选择 **仅退出 JNest**。

> **权限与首次运行提示**：建议 JNest 与客户端均以普通用户权限运行（若客户端以管理员身份运行，跨进程窗口操作也会要求相同权限）。开源发布包暂未购买商业代码签名，首次启动如遇 Windows SmartScreen 提示，请核对发布来源与 SHA-256 校验值。

## 隐私与安全边界

JNest 完全在本机离线运行：**不修改原生客户端、不注入 DLL、不 Hook 聊天 API、不读取聊天正文，也不会上传任何账号信息或聊天数据。**

| 授权范围内仅做什么 | 绝对不做什么 |
| :--- | :--- |
| 仅通过标准 Win32 API 托管原生客户端主窗口位置、尺寸与置顶层级，退出或弹出时完整恢复为独立窗口。 | 绝不修改微信 / WhatsApp 主程序文件，绝不注入 DLL 或 Hook 聊天接口。 |
| 仅在内存中采样已接入窗口导航栏角标小区域用于识别未读数字，截图绝不写入磁盘。 | 绝不读取聊天正文、消息数据库或朋友圈内容，绝不代点会话。 |
| 为区分多开微信账号，仅按需读取当前账号本人资料行（昵称与头像）用于侧栏显示；密钥仅驻留内存并在使用后清零，临时解密副本受当前用户 ACL 保护且用后即删。本地配置文件 `%LocalAppData%\JuChuang\settings.json` 会保存账号标识键与自定义备注名以便下次排序，对外分享排查前请先脱敏。 | 绝不联网上传任何账号资料、联系人、配置或使用遥测数据；识别失败自动回退通用名称，不影响窗口管理。 |

## 系统要求与兼容性说明

<details>
<summary><strong>展开查看系统环境、DPI 缩放与客户端兼容性说明</strong></summary>

- **系统环境**：Windows 11 x64，本机需已安装微信 4.x 或 WhatsApp Windows 桌面客户端（所有登录、聊天与收发均在原生客户端内完成）。
- **DPI 缩放**：已完成 100% 与 200% 固定缩放比例下的冷启动验证；运行期间动态切换系统显示缩放比例可能导致窗口边缘错位，重启 JNest 即可恢复。
- **窗口托管边界**：微信图片、视频、文件预览、设置页和内置网页等辅助窗口不会被当作账号主窗口接入，其中大尺寸功能弹窗会自动居中显示。工作区临时锁仅保护 JNest 界面，不会锁定客户端进程本身。
- **微信多开互斥锁自修复说明**：仅当本机历史残留的异常 `Deny-Everyone` ACE 导致微信单实例互斥锁无法打开且原始 DACL 已丢失时，自修复才会写入空 DACL 恢复多开能力（在当前微信进程全部退出前该互斥锁访问不受限且不可逆，全部退出重启后由微信重新创建）。
- **客户端兼容性**：微信或 WhatsApp 后续大版本更新可能调整窗口结构或角标样式，影响接入与未读识别。
- **免责声明**：JNest 为独立开源项目，与腾讯、微信、WhatsApp 或 Meta 无任何官方关联。

</details>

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
