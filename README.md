# RideLite

RideLite 是一款面向 Windows 11 的轻量骑行台训练助手，专注于结构化训练，不需要虚拟地图或骑行动画。

**项目状态：** Windows 11 x64 验证版。可用内置模拟课程测试，蓝牙 ERG 和心率带仍待实机验证。

[需求与开发进度](REQUIREMENTS.md) · [Windows 实机测试清单](TESTING.md)

## 验证范围

- 从 Intervals.icu 同步多周课程，默认显示今日训练，也可选择其他日期的课程。
- 通过蓝牙连接智能骑行台和心率带，按训练阶段自动调整 ERG 目标功率。
- 在同一屏查看功率、踏频、心率和倒计时，随时调整强度或切换训练段。
- 骑行中持续保存数据，中断后可续骑，结束后导出 FIT 文件供手动上传至 Strava。

## 本地构建

- Windows 11 x64 安装 .NET 10 SDK 后运行 `Build.cmd`，自动测试并生成 `artifacts/win-x64/RideLite.exe`。
- 跨平台核心验证：`dotnet run --project Tests -c Release`。默认离线运行，不访问个人账号。
- 可选只读日历验证：设置环境变量 `INTERVALS_ATHLETE_ID` 和 `INTERVALS_API_KEY`，运行 `dotnet run --project Tests -c Release -- --calendar`。不要将密钥写入仓库。
