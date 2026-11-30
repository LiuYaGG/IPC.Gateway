# 通过 Hilscher cifX 采集 PROFINET 输入过程映像

适用于网关运行在 Windows 上、同机装有 Hilscher cifX 板卡、板卡已配置为 PROFINET IO Controller 并正在与现场从站交换数据的系统。可以采集 RKC COM-ME-4 温控通信模块，以及带 PROFINET IO Device 通信卡的变频器。每个产品使用厂家提供的 GSDML 和现场工程的实际偏移。[RKC COM-ME-4 GSDML](https://www.rkcinst.co.jp/english/field_network_category/profinet/) · [Hilscher 主站配置手册](https://www.hilscher.com/fileadmin/cms_upload/en-US/Resources/pdf/PROFINET_IO_IRT-Controller_DTM_OI_08_EN.pdf)

## 准备工程与板卡

1. 在 Windows 安装适配本机板卡和网关进程位数的 NXDRV-WIN。驱动的系统 DLL 名称为 `cifX32DLL.dll`，厂商提供 32 位及 64 位版本。安装可选原生 PLC 插件后，在设备管理中选择 **PROFINET IO Controller · cifX 输入映像（Windows）**。[Windows 驱动](https://hilscher.atlassian.net/wiki/spaces/CIFXDRV/pages/80905587) · [cifX API 与 .NET](https://hilscher.atlassian.net/wiki/spaces/GLOBALSUP/pages/122812845)
2. 在 Hilscher 工程工具中确认板卡名、通信通道、输入区编号，以及每个子模块的输入数据范围、数值类型、字节序和 IOPS（数据提供者状态）字节位置。输入区必须能读到 IOPS。对依赖主机握手的输入区，请为该区安排单一读取者；另一个周期程序同时调用 `xChannelIORead` 会参与同一握手。现有主控程序继续负责总线启动、看门狗、输出及状态握手。[Hilscher 启动与驱动说明](https://hilscher.atlassian.net/wiki/spaces/GLOBALSUP/pages/122806785) · [IOPS/IOCS 工程示例](https://hilscher.atlassian.net/wiki/spaces/GLOBALSUP/pages/122802112)
3. 填写设备参数。板卡名通常形如 `cifX0`，通道和输入区从 0 编号。映像起始字节及读取区间长度由现场工程给出，必须覆盖所有目标数据与相应的 IOPS。确认数值采用大端或小端。保存后通过连接诊断检查板卡身份、协议、控制器角色、输入区大小及运行状态。

## 配置点位

假设工程把两个 16 位输入数分别映射在字节 4–5 和 6–7，对应子模块 IOPS 位于字节 8，数值采用大端。设备参数中的映像起始字节可填 4，区间长度填 5。下列编号是演示工程，实际温度、转速或状态字的偏移以本机工程为准。

| 地址 | 数据类型 | 结果 |
| --- | --- | --- |
| `IN/4@8` | Int16 | 用字节 4 和 5 组成有符号整数；先检查字节 8 的 IOPS。 |
| `IN/4@8` | Int16Array，元素数 2 | 从同一份输入映像取两个连续整数。若只取第二个，使用 Int16、元素数 1、元素偏移 1。 |
| `IN/4.2@8` | Bool | 读取字节 4 的第 2 位，位号 0 表示最低位。 |
| `IOPS/8` | Byte 或 UInt8 | 查看提供者状态的原始字节。一般运行正常时为 0x80。 |

地址使用输入区内从 0 起的绝对字节偏移。每个普通数据点在 `@` 后指明所属子模块的 IOPS。数组限同一子模块内的连续数据，多字节整数和浮点数组按元素解码。缩放和单位按现场设备手册配置。同一板卡通道的同一个输入区建议只建一台网关设备，把多个从站分别放入分组，避免多个会话争用相同的输入握手。

每批最多 512 个点位，共用一次输入映像读取。IOPS 的有效位清零时，该子模块数据点报告读取失败，其他子模块继续刷新。使用 `IOPS/偏移` 仍可看到原始状态。总线未进入 OPERATE 或板卡读取失败时整台设备报告故障，由网关重连。过程映像对应总线最近一次更新，采集间隔和实物状态刷新间隔由网关与总线各自决定。

## 部署范围与验证

该接入需要本机板卡及已配置的主站工程。若装有 cifX 的主站在另一台 PLC 或工控机上，仅填写它的 IP 无法读取其本地映像。插件提供输入读取，现场的设备控制字、运行命令和配置继续由原有控制程序负责。在 A/B 高可用环境中，接管业务的节点也需要具备可用的本地映像；网关角色切换本身不会执行 PROFINET 控制器冗余切换。

Linux 上的 Hilscher 用户态驱动需要初始化并取得板卡控制权，厂商说明每块卡同一时刻只允许一个应用访问。当前采集实现面向 Windows 的已配置主站。Windows x64 已使用按照厂家 C 头文件编译的隔离 DLL 验证句柄宽度、结构体大小与偏移、协议及角色校验、字节序、数组、IOPS 坏点隔离及断线重连。实机验收应将至少一组正常值及一个断开子模块的 IOPS 与工程工具对照。[官方头文件](https://github.com/HilscherAutomation/nxdrvlinux/blob/483348236a2e1fc0fc9207cf483e9f246278382f/libcifx/Toolkit/Common/cifXAPI/cifXUser.h) · [Linux 驱动使用条件](https://hilscher.atlassian.net/wiki/spaces/CIFXDRV/pages/80905444)
