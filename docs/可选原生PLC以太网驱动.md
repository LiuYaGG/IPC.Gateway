# 原生 PLC 以太网驱动插件

`IPC.Gateway.NativePlcPlugins` 是独立的 .NET 10 驱动插件。设备管理和协议诊断按本机成功加载的驱动生成选项、数据类型与地址示例。模块包含 PLC、机器人、工业仪表和机床网口适配。设备事件协议另有独立安装包。[工厂设备网口驱动与验收](工厂设备网口驱动与验收.md)

## 选择协议和地址

表内端口是网关创建连接时预填的值。请与 PLC 工程中的监听端口核对。所有示例地址均须在目标 CPU 中实际存在。

| 适用设备与网口模式 | 预填端口 | 可用于首次试读的例子 | 当前覆盖范围 |
| --- | ---: | --- | --- |
| 基恩士 KV，KV Host Link | 8501 | `DM100` 选 UInt16，`MR100` 选 Bool | R/MR/LR 继电器与 DM/EM/FM 字区，连续读写和数组。地址后缀由数据类型决定 |
| 松下 FP，MEWTOCOL-COM | 9094 | `DT100` 选 Int16，`R10F` 选 Bool | X/Y/R/L 触点和 DT/LD/FL 字区，按站号访问。PLC 侧选择 COM 模式 |
| 松下 FP7 内置 LAN / FP2 ET-LAN 同层，MEWTOCOL-DAT | TCP / UDP 8000，按工程修改 | `DT100` 选 UInt16，`DT100.15` 或 `R10F` 选 Bool | 50H、51H 字区读写和 52H、53H 触点读写，支持数值数组、连续位段、按物理区间合读与分帧 |
| 松下 FP7，MEWTOCOL7-COM 单帧读诊断 | 32769 | `CPU.STATUS`、`CPU.SERIES`、`CPU.MODEL` 均选 String | 使用 STRD 读取 CPU 状态原文、系列代码、型号代码。用 `MMRD:` 加现场确认的读取参数（仅大写英文字母与数字），返回原样的读取数据字段。支持单站直连 EEE 或指定站号。端口按实际 FP7 LAN 工程填写 |
| 永宏 FBs，FACON 以太网桥接 | 500 | `R100` 选 UInt16，`M100` 选 Bool | X/Y/M/S/T/C 触点和 R/D/F/RT/RC 寄存器。支持连续访问及离散地址混合读，站号 1～254 |
| 横河 FA-M3，PC Link（ASCII／Binary，TCP／UDP） | 12289 | `D100` 选 UInt16，`D200` 选 Float，`I1` 选 Bool | CPU 1～4。D/R/B/W 支持 16、32、64 位字数据和数组。X/Y 物理点须在同一有效槽位。[格式、地址和批读限制](横河PCLink.md) |
| GE Fanuc / Emerson，SRTP | 18245 | `%M1` 选 Bool，`%R1` 选 UInt16 | 地址从 1 开始。%I/%Q/%T/%M/%G/%SA/%SB/%SC/%S 支持位及位数组，%S 只读。%R/%AI/%AQ 支持 16、32、64 位整数、浮点数及数组。支持相邻点合读和跨帧分段 |
| LS ELECTRIC XGT / XGB，XGT FEnet | TCP 2004，UDP 2005 | `%MX10` 选 Bool，`%DW100` 选 Int16，`%DD100` 选 Float | 从 CPU 系列中选择实际型号。X/B/W/D/L 分别表示位、字节、字、双字、长字。数值区按连续字节读写，位访问每帧最多 16 项。选择 UDP 时请将端口改为 2005 或设备配置值 |
| 丰炜 VS 系列，VS Computer Link | 1000，可选 TCP / UDP | `D100` 选 Int16，`D100.B` 选 Bool | VS-ENET2-EC 模块选择 VIGOR 通信模式。X/Y 用八进制，支持 M/S/SM、D/SD/R、定时器与计数器及其触点。C200～C255 按 32 位访问。站号填写 0～254 |
| 山武 / Azbil NX，CPL/TCP | 1252 | `4096` 或 `0x1000` 选 UInt16 | 按 NX 参数表的通信地址读写 16 位有符号或无符号值及数组。连续 RD/WD 单帧最多 28 个参数。数据缩放和写权限以 NX 模块及参数编号为准 |
| 汇川 Easy 系列，Easy Ethernet | 5000 | `D100` 选 Int16，`D100.3` 或 `X10` 选 Bool | 原生二进制读写。X/Y 元件号用八进制，M/S/B 和 D/R/W 使用十进制。支持字内位、8/16/32/64 位数值和数组。UB/UW 支持项目提供的十六进制绝对位地址 |
| 维控 LX6V / LX6S / A520～A523，CIP 身份诊断 | 33818 | `ProductName` 选 String，`Status` 选 UInt16 | 端点开放标准 CIP Identity 时，七项属性支持单读、整组读和不支持整组时的单项回退。GVL 项目变量读写待厂家报文资料或对照样例 |
| 捷太格特 TOYOPUC，Computer Link TCP | 1025 | `P1-D0100` 选 UInt16，`P2-M0010` 选 Bool | 按 PC10G 标准模式映射 P1/P2/P3 程序区，另支持 B 文件寄存器。地址数字按十六进制解释 |
| 安川 MP，218IF Extended MEMOBUS 二进制 TCP | 10001 | `HR0` 选 UInt16，`COIL0` 选 Bool | HR/IR 字区和 COIL/INPUT 位区使用设备工程映射的零基十进制地址。目标 CPU 可选 0～15，PC 源 CPU 为 0 |
| 富士 MICREX-SX SPH，SX Loader Command | 507 | `M1.1000` 选 UInt16 | 标准内存 M1、保持内存 M3、系统字区 M10。支持 16/32/64 位数值和数组。目标 CPU 可选 0～7 |
| CIMON PLC，Ethernet HMI Service | 10260 | `D100` 选 UInt16，`M0F` 选 Bool | CIMON PLC 作为服务端，D 字区支持 Int16、UInt16 及数组，X/Y/M/K/L 位区支持 Bool 及数组。位地址末位是十六进制位号 |
| 信捷 XD/XL，开放内部协议的以太网口 | 502 | `D100` 用 UInt16，`HD100` 用 Float，`M7` 用 BoolArray | 原生 24 位地址，独立命令读取及写入字区、位区，支持按物理区间合读、按帧长度拆包和写入回显检查。X、Y 地址使用八进制，站号可配 |
| 台达 AH/AS，EtherNet/IP Register Objects | 44818 | `D100` 用 Int16，`D100.3` 用 Bool，`HC0` 用 Int32 | X/Y/D/M/S/T/C/HC/SM/SR 厂商寄存器对象。连续数组按属性寻址，离散标量使用 CIP Multiple Service Packet。控制器拒绝此服务时回退到单属性读。X、SM、SR 只读 |

读写权限还取决于 CPU 模式、模块写保护和设备工程映射。网关的「连接测试」用于检查连接及驱动所需的握手，核对站号、CPU 和地址时请再执行一次「单点读」。

**TCP 与 UDP 的选择。** 支持两种传输的还有基恩士 KV、永宏 FACON、松下 MEWTOCOL-COM／FP7 MEWTOCOL7-COM、横河 FA-M3 PC Link、TOYOPUC Computer Link、CIMON HMI、安川 MP Extended MEMOBUS。在设备或协议诊断中选择与控制器工程一致的传输。CIMON HMI 的常用端口是 TCP 10260、UDP 10262；LS FEnet 是 TCP 2004、UDP 2005。使用默认端口时切换传输会同步带入相应端口；自定义端口保留。UDP 以实际读到设备响应为连通依据。[基恩士接口规格](https://www.keyence.com/products/controls/plc-terminal-block-type/kv_nano/specs/) · [永宏通信手册](https://resource.fatek.com/index.php/2026/11/17/fbs-hw-en-012/) · [松下以太网配置](https://infohub.industry.panasonic.eu/data/fpwin/en/topics/t-0000017939.html) · [横河连接手册](https://web-material3.yokogawa.com/Connections_Manual.us.pdf) · [TOYOPUC 2PORT-EFR](https://www.jtekt.co.jp/products/machine-tool/e/mecha/toyopuc/t_2port_efr/index.html) · [CIMON 以太网服务](https://cimon.atlassian.net/wiki/spaces/PLC/pages/4694933572/Ethernet) · [安川通信手册](https://www.yaskawa.com/delegate/getAttachment?cmd=documents&documentId=SIEPC88070004&documentName=siepc88070004q_21_3.pdf)

## 编译与安装

1. 在 Visual Studio 打开根目录的 `IPC.Gateway.slnx`，选择 **Release**，生成 **IPC.Gateway.NativePlcPlugins** 项目。也可以在仓库根目录执行 `dotnet build src/IPC.Gateway.NativePlcPlugins -c Release`。
2. 从 `src/IPC.Gateway.NativePlcPlugins/bin/Release/net10.0/` 取出 **IPC.Gateway.NativePlcPlugins.dll** 和 **IPC.Gateway.NativePlcPlugins.ipc-driver.json**。也可用仓库的 [生成可选网口驱动包](../script/windows/生成可选网口驱动包.ps1) 脚本同时生成两套插件。FOCAS2 另需与部署系统及进程位数匹配的厂商 SDK 和本机适配库。
3. 使用包含本次驱动目录和协议诊断改动的网关。将两文件放入**网关程序目录下的 Drivers 文件夹**，与已有驱动并列。启用了强制验签的站点，在「安装升级 → 驱动与兼容性」中按站点现有策略签名并信任该插件。
4. 重新启动网关服务，刷新网页。在「设备管理」新建通道，选择对应的驱动，再添加设备；也可先到「协议诊断」直接填写 PLC 地址进行单点读和批量读。选择数据类型后，界面会给出该驱动对应的标签地址示例。
5. **双机热备**部署时在 A、B 都安装插件。需要在集群中写 PLC 时，两台网关还需在 `Gateway:HighAvailability:VerifiedWriteDriverSha256` 中登记经核验的插件 DLL 的 SHA-256，重启相应服务使配置生效。插件签名与热备写入白名单分别核验。更换 DLL 后重新核对摘要。
6. 卸载时先停对应网关服务，移除上述两个文件，再启动服务并刷新网页。该插件的协议选项随之消失；项目中原有设备的配置仍保留。再次安装同一驱动 ID 的插件后可继续使用。

## 验证范围与协议资料

### 松下 MEWTOCOL-DAT 网口设置

1. 在 FP7 的用户连接中启用连接，操作模式选择 MEWTOCOL-DAT，并选定 TCP 或 UDP、PLC 地址和端口。TCP 将 PLC 设为自动开放的服务器。网关的 8000 是可修改的预填端口。PLC 如限定对端端口，在网关「本地端口」中填入该端口。填 0 时由操作系统分配。
2. FP7 直接连接时网关模式选 FP7，目标站号为 1，源连接号填 1～16；连接 FP2 ET-LAN 或在 FP7 工程启用 FP2 兼容时选 FP2-ET-LAN。同层通信在网关填写不同的源站和目标站（1～64），与 PLC 工程对应。两种模式的逐帧最大字数分别是 2038、1020。多层中继、路由链未实现。
3. 先在「协议诊断」读一个现场存在的 DT 字，再读触点。可访问字区 WL、WR、WY、WX、SV、EV、LD、DT、FL，以及对应特殊区专用名称 SWR、SDT。字地址是该区域的 16 位起始字编号，CPU 实际分配的大小可能更小。普通字内位以十进制表示，如 `DT100.15`；继电器地址的最后一位以十六进制表示，如 `R10F` 是 WR10 的 bit 15。多字整数、浮点数依次占用 2 或 4 个连续字，低位字在前。输入/特殊区的实际写权限由 PLC 决定。
4. 相邻 Bool 采集会合并读取覆盖的字。写 Bool 数组时，首尾不完整字采用单触点写，只对完全包含在配置范围内的整字进行批写。写入跨多个报文时，现场断开可能使先前报文已生效，需按当前设备值核对。

DAT 的同层 LAN 格式含固定头、载荷长度和互换的源/目标站号。响应还需匹配请求命令（高位为 1），结束码 FFH 表示成功。此格式没有独立帧号，网关对同一连接串行收发；UDP 的重复或乱序响应在命令、站号和长度都相同时无法凭报文区分。对传输可靠性有要求时按厂家建议选 TCP。隔离测试覆盖两类头设置、拆分 TCP 包、UDP、字读写、跨字的触点数组、非法地址错误和最大长度分段。实际 PLC 需核对站号、内存分配和用户连接设置。[松下 MEWTOCOL 数据传输命令第 2 章](https://mediap.industry.panasonic.eu/assets/custom-upload/Factory%20%26%20Automation/PLC/Manuals/mn_all_plcs_mewtocol_user_pidsx_en.pdf) · [FP7 LAN 手册第 3.6、8.2 节](https://mediap.industry.panasonic.eu/assets/download-files/import/mn_fp7_cpu_lan_user_pid_en.pdf) · [FP2 ET-LAN 手册第 8.4.1 节](https://mediap.industry.panasonic.eu/assets/download-files/import/mn_63489_0060_en_fp2_etlan_technical.pdf)

### 其他网口

LS FEnet 和丰炜 VS 均验证了 TCP 与 UDP 回环。UDP 的连接测试只建立本地套接字，请执行单点读确认 PLC 能应答。GE 离散区用厂商给出的非字节对齐数据核对位序。汇川 Easy 用独立客户端和模拟器核对了地址、写入和回读。本表的端口、寄存器映射和性能仍需按照现场 CPU 与扩展模块验收。

松下 FP7 的 STRD 回包以公开的实机数据向量核对，包括 CRC、系列和型号。MMRD 的地址栏填写命令名之后的参数，CRC、帧号及结束符由驱动生成。采集范围应能在一个 4096 字符帧内应答；例如现场确认对应参数后可输入 `MMRD:D001G0DT0000000001000`。普通 DT 地址到 MMRD 参数的自动换算、内存回包的数值类型映射、分帧续读和 MMWT 写入仍待具体机型的命令参考或实机对照。详见[松下 FP7 LAN 手册第 8.4 节](https://mediap.industry.panasonic.eu/assets/download-files/import/mn_fp7_cpu_lan_user_pid_en.pdf)和[STRD 实机回包校验样例](https://github.com/OpenLogics/MewtocolNet/blob/master/MewtocolTests/BCCBuilderChecks.cs)。

- [LS ELECTRIC XBL-EMTA 使用手册](https://ssq.ls-electric.com/uploads/document/17422755756460/User_s%20Manual_XBL-EMTA_ENG_V2.0_20241023.pdf) · [丰炜 VS 通信协议](https://www.vigorplc.com/v_comm/inc/download_file.asp?fid=19716&re_id=2853) · [丰炜以太网模块配置](https://www.vigorplc.com/v_comm/inc/product_file_download.asp?customer_id=2853&file_name=p_190926_00616.pdf&id=443709&lang=1)
- [Azbil NX 通信手册第 10 章](https://www.azbil.com/products/factory/download/manual/CP-SP-1345E-01.pdf) · [GE Fanuc GFK-0585 第 3 章，参考存储区与位序示例](https://www.astor.com.pl/wsparcie/dokumentacja-techniczna/pobierz/GE/Sterowniki%20PLC/VersaMax/Podr%C4%99czniki/gfk0585a.pdf) · [汇川 Easy 互操作测试所用参考实现](https://github.com/dathlin/HslCommunication)

本次验证使用隔离的本机 TCP 端点和网关真实插件加载流程。回环覆盖协议报文、地址校验、数组、批读及写入错误处理；实体 PLC 的固件、模块配置和读写权限需在现场核对。

- [基恩士 KV 用户手册入口](https://www.keyence.com/support/user/controls/plc/manual/terminal/) · [松下 MEWTOCOL 用户手册](https://industry.panasonic.eu/storage/custom-upload/Factory%20%26%20Automation/PLC/Manuals/mn_all_plcs_mewtocol_user_pid_en.pdf) · [永宏 FBs 通信协议附录](https://resource.fatek.com/index.php/2026/11/17/fbs-hw-en-101/)
- [横河 PC Link 命令手册，第 3 章](https://web-material3.yokogawa.com/IM_34M6P41-01E.us.pdf) · [GE SRTP 公开互操作实现](https://github.com/Campajroska/jGESRTP) · [TOYOPUC Computer Link 接口与地址说明](https://plc-comm-docs-site.fa-labo.com/computerlink/)
- [安川 MP3000 消息通信手册](https://www.yaskawa.eu.com/Global%20Assets/Downloads/Technical_Documentation/MP_Machine%20Controller/MP3000%20Series/MP3000%20Series/MP3000_Series_Message_Communications_USER_S_MANUAL_SIEP_C880725_35.pdf) · [富士 SPH 以太网模块手册入口](https://www.fujielectric.com/products/drives_inverters/plc/product_series/sph_product_information_computercom_manual.html) · [CIMON PLC Ethernet HMI 服务协议](https://cimon.atlassian.net/wiki/spaces/PlcKorea/pages/4440686655)
