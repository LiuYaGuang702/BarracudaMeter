# Razer Barracuda X Meter

梭鱼 X 电量助手是一个非官方的 Windows 托盘工具，专门监控 Razer Barracuda X 2022 在
USB 2.4G 模式下的真实电量和充电状态，并可选自动切换 Windows 默认播放设备。它不提供
EQ、蓝牙管理、固件更新或其他耳机设置。

> **非官方声明**：本项目由个人维护，与 Razer Inc. 没有隶属、授权、认可或技术支持关系。
> Razer、Barracuda X 及相关名称和商标归其各自权利人所有。

## 功能

- Windows 系统托盘显示电量数字。
- 左键状态浮窗显示连接、电量、充电状态和最后更新时间。
- 右键菜单提供状态查看、立即刷新、低电量通知开关和退出。
- 连接、断开、开始充电、低电量和充满通知会去重，不重复弹出。
- 查询失败显示 `--%`，绝不会把失败伪装成 `0%`。
- 可选自动切换 Windows 播放设备：连接时切到梭鱼 X，断开时恢复原设备。
- 主浮窗关闭后后台仍继续监控；只有托盘菜单中的“退出”才结束进程。

## 已验证支持范围

当前只针对以下设备分支实测：

| 项目 | 要求 |
| --- | --- |
| 耳机 | Razer Barracuda X 2022 |
| 连接 | USB 2.4G 接收器 |
| USB VID | `0x1532` |
| USB PID | `0x0552`、`0x0550` |
| HID Usage Page | `0xFF00` |
| 系统 | Windows 10 或 Windows 11 |
| 程序架构 | x86（可运行在 x64 Windows） |
| 运行库 | .NET Framework 4.8 Runtime |

其他 Barracuda 型号、其他 PID 和蓝牙连接不在支持范围内。`0550` 支持基于
[openbarracuda Issue #1](https://github.com/nanomad/openbarracuda/issues/1) 和
[PR #2](https://github.com/nanomad/openbarracuda/pull/2) 中对 `RZ04-0443 / RC30-0403`
的实机报告；Windows 版本仍需要在对应接收器上完成最终验证。

## 电量百分比如何获取

电量不是通过电压曲线估算的。程序使用两个阶段的只读流程：

1. 程序优先通过 `AWToolLIB2.dll` 以 x86 .NET 程序集打开 `VID 0x1532 / PID 0x0552`
   或 `PID 0x0550` 接收器，完成 HID/PA 会话初始化，并读取一次 2.4G 连接状态；
   若旧版 DLL 不识别 `0550`，Windows 原生 HID 路径会按 openbarracuda PR 的报告布局
   执行只读连接查询。
2. 官方句柄关闭后，项目自己的 `ChargingStatusMonitor` 使用 Windows 原生 HID 输入/输出
   流发送只读 PA 查询。
3. 查询结束时，接收器返回包含 `class 0x03 / register 0x21` 的 SOC 子帧。程序只接受
   经过固定协议标记校验、且值处于 `0..100` 的字节作为真实百分比。
4. 连续三次成功采样用于平滑显示：首个样本立即显示，变化值需要后续一致样本确认。
5. 连续查询失败达到阈值后，电量状态变为不可用并显示 `--%`；电压、时间戳和帧序号
   都不会被换算成百分比。

`AW_GET_BAT_VOLTAGE` 返回的是毫伏电压，仅用于诊断时参考，不能代表电量百分比；当前
托盘和浮窗不会使用它计算电量。

## 充电状态如何获取

充电状态与电量百分比是两条独立数据路径：

- 后台只读监听 `0xFF00` HID 输入报告。
- 只有同时满足报告 ID、固定协议标记和字段结构的报告才会被接受。
- 已验证的字段值 `0x01` 表示正在充电，`0x00` 表示未充电；其他值显示状态未知。
- 充电状态不参与电量三次采样平滑，因此插线或拔线后会立即更新。
- 没有可验证报告时显示“状态未知”，不会根据电压上升、时间或电量变化推测充电。

为避免两个读取线程抢同一输入帧，电量事务开始前会暂停常驻监听，查询结束后恢复；设备
拔出、句柄异常和线程停止路径都会释放 HID 句柄并回到未知状态。

## 安装与使用

解压后双击
`Start-BarracudaMeter.cmd` 即可运行，不需要打开源码目录，也不需要安装 Visual Studio
或 MSBuild。便携包只包含运行所需的 EXE、`AWToolLIB2.dll`、启动入口和极简说明。

系统要求：Windows 10/11 和 .NET Framework 4.8 Runtime。程序为 x86，可运行在常见的
x64 Windows 上；如果系统已经装有 .NET Framework 4.8，用户无需额外配置。

### 直接运行

1. 安装 .NET Framework 4.8 Runtime。
2. 确认耳机已开机、绿色指示灯表示 2.4G 在线。
3. 将 `BarracudaMeter.exe` 与 `AWToolLIB2.dll` 放在同一目录。
4. 双击 `BarracudaMeter.exe`。首次启动后图标可能位于任务栏隐藏托盘区域。
5. 右键托盘图标可刷新、切换低电量通知、切换自动音频或退出。

## 自动切换音频

自动音频开关默认开启，状态保存在本机 `settings.json`。它只操作 Windows 的默认播放
端点，不改变音量、EQ、麦克风、蓝牙配对或耳机内部设置。

工作方式：

1. 程序每 2.5 秒读取一次已经确认的 2.4G 耳机连接状态；这条检查不读取电量，也不
   增加电池协议查询频率。
2. 第一次检测到耳机在线时，记录 Windows 的 Console、Multimedia、Communications
   三个播放角色，然后把它们切到 `Razer Barracuda X 2.4`。
3. 耳机断开后，只在当前仍是程序接管的端点时恢复原设备，避免覆盖用户后来做出的选择。
4. 如果耳机仍在线时用户手动切回扬声器或显示器，程序会记录这次手动覆盖，并在本次
   连接期间停止抢回耳机；耳机断开并重新连接后，自动切换重新生效。
5. 关闭开关会立即尝试恢复程序保存的原设备；再次开启后从下一次连接重新建立会话。

Windows 默认设备切换使用系统 Core Audio 的 PolicyConfig COM 接口。该接口不是正式的
托管 API，因此失败时只显示一次警告，不会影响电量、充电状态和托盘监控。蓝牙立体声端点
会被识别，但 Hands-Free/免提端点会被排除，避免误切到低音质通话模式。

### 从源码构建和生成发布包

需要 Visual Studio 或 .NET Framework 4.8 Developer Pack（Targeting Pack）以及 x86
MSBuild。根目录的 `AWToolLIB2.dll` 必须存在，运行：

```powershell
.\build-portable-release.ps1
```

脚本会执行 Release x86 重建、检查 PE Machine `0x014C`，并生成 `release-portable-x86`
便携文件夹和 `BarracudaMeter-portable-x86.zip` 压缩包。发布包不会包含源码、测试文件、
构建缓存或开发工具。

维护者可查看 [开发目录说明](docs/DEVELOPMENT.md)，了解协议、设备、后台服务和界面代码各自所在的位置。

## 状态含义

- `2.4G 在线`：接收器和耳机连接状态均已确认。
- `未连接`：没有检测到接收器，或耳机不在绿色 2.4G 链路上。
- `--%`：连接可能仍在线，但本轮没有拿到经过验证的 SOC；这不是 `0%`。
- `正在充电`：收到了经过协议校验的充电报告。
- `未充电`：收到了经过协议校验的未充电报告。
- `状态未知`：尚未收到可验证的充电状态报告。

## 已知限制与排查

- 当前支持接收器 PID `0552` 和 `0550`。PID `0584` 或其他编号不在支持范围内。
- `0550` 路径使用 openbarracuda PR 记录的报告 ID `0x02` 和 PA 寄存器查询；它与 `0552`
  的 Windows 报告布局不同，不能只替换 PID 常量。
- 如果显示 `--%`，先关闭其他可能访问接收器的程序，耳机关机后重新开机，并拔插
  USB 接收器建立新的 2.4G 会话。
- Windows 可能把图标收进隐藏托盘区域；可在任务栏设置中将其设为始终显示。
- Explorer 重启后程序会重新注册图标，但最终显示位置仍由 Windows 任务栏策略决定。
- 本工具不管理蓝牙、EQ、配对或固件；自动音频功能只改变 Windows 默认播放端点，
  不修改耳机内部设置。

## 依赖和第三方文件

程序使用 Windows 内置的 `hid.dll`、`setupapi.dll` 和 `kernel32.dll`，并依赖第三方
闭源 `AWToolLIB2.dll` 完成接收器初始化。该 DLL 的版本、架构和校验值见
[THIRD-PARTY-NOTICE.md](THIRD-PARTY-NOTICE.md)。免责声明不等于第三方授权；任何继续
分发者都必须自行确认其法律依据。

## 许可证

本项目自主编写的源代码采用 [MIT License](LICENSE)。MIT License 不覆盖
`AWToolLIB2.dll`、Razer 商标、Razer 软件、设备固件或任何第三方内容。
