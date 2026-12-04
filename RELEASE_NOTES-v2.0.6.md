# JNest v2.0.6

## 消息提醒

- 修复已读消息延迟弹出 Toast 的问题。窗口查看状态发生切换时，JNest 会丢弃旧截图并重新检测。正在查看账号或确认未读角标清零时，会移除对应的旧通知。
- 微信头像只在识别到可靠的未读数字时显示角标，避免将微信内其他位置的红点显示到头像上。WhatsApp 的头像提醒保留纯红点显示。

## 界面

- 「关于 JNest」的产品介绍与隐私正文统一使用 `#344054` 和 13 DIP 字号。
- 任务栏闪烁说明改为「有新消息时，JNest 的任务栏图标会闪烁」。
- 新消息提示音说明改为「收到新消息时，播放 Windows 提示音」。

## Windows x64 下载

- `JNest-v2.0.6-SelfContained-win-x64.zip` 自带 .NET 运行时。
- `JNest-v2.0.6-FrameworkDependent-win-x64.zip` 需要 .NET 10 Desktop Runtime x64。
