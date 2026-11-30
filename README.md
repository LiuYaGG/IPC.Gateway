**在线演示**：[IPC Gateway 演示系统](https://liuyagg.github.io/IPC-Gateway-Demo/)**（使用模拟数据，无需连接 PLC）

**项目交流/技术支持**：Q 2673904969。

**教程请关注微信公众号**：.NET开源码农

# IPC Gateway 工业边缘网关

IPC Gateway 面向制造业现场，连接 PLC、仪表和上位系统，将设备采集、数据处理、规则与脚本、MQTT/OPC UA 服务、历史记录及运维管理集中到一个 Web 系统中。

后端采用 **.NET 10 / ASP.NET Core**，前端采用 **Vue 3 / TypeScript / Ant Design Vue**。支持 Windows 服务、Linux systemd 和 Docker 部署。

[开发文档](docs/文档导航.md) · [架构与目录](docs/架构与目录说明.md) · [发布部署](docs/发布部署指南.md) · [ZIP 升级](docs/ZIP升级操作指南.md) · [双机热备与反向代理](docs/双机热备与防双主及反向代理部署指南.md)

## 支持的协议与驱动

### 随网关提供

| 类别               | 协议与驱动                                                                                                                         |
| ------------------ | ---------------------------------------------------------------------------------------------------------------------------------- |
| 内置驱动           | Modbus TCP、Modbus UDP、DL/T 645-2007、CJ/T 188-2004 / 2018、Virtual PLC（模拟）                                                   |
| PLC 与工业网络     | 西门子 S7、罗克韦尔 Logix CIP / PCCC、EtherNet/IP（显式消息和周期 I/O）、三菱 MC（3E / 4E）和 MC 1E、欧姆龙 FINS、倍福 TwinCAT ADS |
| 串口与现场总线     | Modbus RTU / ASCII、三菱 Q/L 串口、CANopen（SLCAN）                                                                                |
| 上位系统与设备服务 | OPC UA Client、OPC DA（Windows）、MQTT / Sparkplug B 南向订阅、SNMP v1/v2c/v3、BACnet/IP、DNP3 TCP Master                          |

内置驱动随核心提供，其余常规驱动由标准发行包中的 `IPC.Gateway.LegacyProtocolPlugins` 加载。具体传输、数据类型及读写权限以设备型号、固件和驱动能力为准。[发布与平台要求](docs/发布部署指南.md)

### 可选驱动插件

两个可选插件合计提供 **43 个驱动项**。安装到网关的 `Drivers` 目录并通过当前验签策略后，可在设备管理和协议诊断中选择。原生网口插件还提供 **13 张型号点表**。[安装、选型与验收](docs/工厂设备网口驱动与验收.md) · [型号设备模板](docs/型号设备模板.md)

| 插件与设备                        | 协议与驱动                                                                                                                                                                                                                                      |
| --------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 原生网口 · PLC                    | 基恩士 KV Host Link、松下 MEWTOCOL-COM / MEWTOCOL-DAT / FP7 MEWTOCOL7-COM、永宏 FACON、丰炜 VS Computer Link、横河 FA-M3 PC Link、GE SRTP / EGD、LS XGT FEnet、TOYOPUC Computer Link、安川 Extended MEMOBUS、富士 MICREX-SX、CIMON Ethernet HMI |
| 原生网口 · 国产 PLC               | 信捷 XD/XL 内部以太网协议、汇川 Easy Ethernet、台达 AH/AS EtherNet/IP 寄存器对象、维控 LX6 系列 CIP Identity 设备身份读取                                                                                                                       |
| 原生网口 · 机器人                 | FANUC SNPX/HMI、KUKA EthernetKRL / KukavarProxy / C3 Bridge、安川 Motoman HSES、ABB RWS 1 / 2、优傲 RTDE v2、越疆 V4 Dashboard 和 V3 / V4 实时反馈、节卡 V3 状态反馈                                                                            |
| 原生网口 · 数控与工装             | FANUC CNC FOCAS2（需厂商 SDK）、MTConnect、Atlas Copco Open Protocol（拧紧结果与曲线）                                                                                                                                                          |
| 原生网口 · 仪表、变频器与现场总线 | 山武 Azbil NX CPL/TCP、理化 RKC COM-ME-2 EtherNet/IP、英威腾 GD350 EC-TX510 显式读取与周期输入、EtherCAT CoE SDO（Linux IgH）、PROFINET 输入映像（Windows cifX，只读）                                                                          |
| 设备事件 · 半导体、电子装配与仪器 | SECS-II / GEM Host（HSMS-SS）、IPC-CFX（AMQP 1.0）、IPC-Hermes-9852（垂直监控）、SCPI（LAN Socket）                                                                                                                                             |

[原生 PLC 协议、地址与读写范围](docs/可选原生PLC以太网驱动.md) · [机器人接口](docs/机器人原生网口采集.md) · [半导体、电子装配与仪器接口](docs/半导体电子装配与仪器网口驱动.md)

## 系统亮点

- 自定义插件

- 万点以下秒级响应

- 北向点位推送，支持OPC UA、MQTT

- 坏点自动隔离

- 设备掉线秒级恢复

- 自定义脚本、数据清洗、规则引擎

- 支持ONNX模型推理

- 网关在线升级

- 双机热备、防双主、主备仲裁

- Nginx\HAProxy反向代理，WebAPI和OPC UA Server支持统一通过代理发布

- 在线技术支持

## 系统能力

| 模块       | 当前能力                                                                                                                                |
| ---------- | --------------------------------------------------------------------------------------------------------------------------------------- |
| 设备与标签 | 通道、设备、分组、标签管理；按协议配置连接参数；批量导入导出；读写权限与采集周期                                                        |
| 协议接入   | 支持默认发行驱动与可选协议插件。详见[支持的协议与驱动](#支持的协议与驱动)                                                               |
| 采集调度   | 设备隔离、批读、超时、失败恢复探测、背压与队列监控；异常点位和设备诊断；万点以下秒级响应                                                |
| 数据类型   | 标量、字符串、数组；按协议展示支持的类型；原始值与当前值查看、完整值抽屉                                                                |
| 数据处理   | 缩放、单位转换、死区、重复值与毛刺过滤、枚举映射、压缩、采样、补点和聚合                                                                |
| 规则引擎   | 阈值、组合条件、流程节点与动作，支持调试和状态查看                                                                                      |
| 脚本与模型 | 脚本中心、数据库写入、本地 ONNX 推理及模型关联标签                                                                                      |
| 北向服务   | MQTT、离线待发队列、Sparkplug B；OPC UA Server 支持安全模式与策略选择、标签浏览、订阅及按权限读写                                       |
| 运行监控   | 大屏、运行总览、设备拓扑、系统资源和健康检查。拓扑按通道汇总离线设备与异常点位，可查看设备、标签及 MQTT、OPC UA、Web API 北向服务详情。 |
| 历史与审计 | 点位历史分页查询、当页 Excel 导出、按完整路径查询历史的 Web API、报警记录、冷热分层与保留策略、操作与配置变更审计                       |
| 账号与权限 | 人员、角色、页面和操作权限，密码策略、登录锁定、API Token 与证书状态                                                                    |
| 运维升级   | 看门狗与单机自恢复、售后快照、安装包、ZIP 升级和程序回滚                                                                                |
| 界面体验   | 黑色菜单、浅蓝背景、白色卡片；中英文切换记忆；表格分页、列宽调整和固定操作列                                                            |

## 系统界面

以下截图来自实际前端，使用独立的**演示假数据**：3 个通道、6 台设备、18 个分组、1500 个标签。
截图不连接现场数据库或 PLC，也不代表实时运行状态、性能结果或真实告警。详见 [截图说明](docs/截图与演示数据说明.md)。

### 大屏总览

设备在线、标签质量、采集趋势、资源使用和核心链路集中展示。

![大屏总览，演示假数据](docs/图片/大屏总览.png)

### 设备概览

按通道组织设备，查看协议、连接参数、采集周期和点位健康率。

![设备概览，演示假数据](docs/图片/设备概览.png)

### 标签与分组

展示多种数据类型、原始值、当前值及标签质量，设备树保留通道、设备和分组层级。

![设备标签，演示假数据](docs/图片/设备标签.png)

### 数组完整值

长字符串与数组可在详情抽屉查看，支持原始值/当前值切换、暂停更新和复制。

![数组完整值详情，演示假数据](docs/图片/数组详情.png)

## 结构与数据流

```text
ipc.gateway/
├── src/                       产品源码与前端
│   ├── IPC.Gateway.Core/
│   ├── IPC.Gateway.DataProcessing/
│   ├── IPC.Gateway.EquipmentEventPlugins/
│   ├── IPC.Gateway.FlowRules/
│   ├── IPC.Gateway.Inference/
│   ├── IPC.Gateway.LegacyProtocolPlugins/
│   ├── IPC.Gateway.Maintenance/
│   ├── IPC.Gateway.Mqtt/
│   ├── IPC.Gateway.NativePlcPlugins/
│   ├── IPC.Gateway.Scripting/
│   ├── IPC.Gateway.Watchdog/
│   ├── IPC.Gateway.Web/
│   └── IPC.Gateway.WebHost/
├── script/
│   ├── windows/               安装、卸载、离线升级、生成安装升级包
│   ├── linux/                 systemd 发布与卸载
│   └── docker/                Dockerfile、Compose、发布与卸载
├── docs/                      中文开发文档、部署说明、参考配置与图片
├── IPC.Gateway.slnx            解决方案入口
├── Directory.Build.props      公共构建配置
└── README.md
```

测试项目、前端测试脚本、模拟器及英文兼容部署脚本已移除。生成的构建与发布产物放在 `artifacts`，不纳入产品源码。

```mermaid
flowchart LR
    Device[PLC 与仪表] --> Driver[协议驱动]
    Driver --> Runtime[采集调度与最新状态]
    Runtime --> Process[清洗与转换]
    Process --> History[本地历史文件]
    Process --> Rule[规则 / 脚本 / 模型]
    Process --> Publish[MQTT / OPC UA]
    Runtime --> Web[Web API / SSE]
    Web --> UI[浏览器管理界面]
    Database[(配置数据库)] <--> Runtime
    Database <--> Web
```

配置数据库支持 SQL Server、PostgreSQL、MySQL 和 SQLite，保存项目配置、账号权限和审计记录。设备状态、实时点值和最近读取错误保存在内存中。服务重启后可读点位等待首次采集，连接失败时显示本次故障。历史、待发消息、证书、脚本和模型文件需要单独持久化与备份。

项目配置文件和项目备份使用 **Protobuf 二进制（`.pb`）**；数据库中的项目版本写入 `payload_binary` 列。升级后首次启动会一次性转换已有项目版本，不再提供旧 JSON 项目文件或 JSON 备份的读取回退。`appsettings.json` 等启动配置和 Web API 仍使用 JSON。详见[项目配置 Protobuf 存储说明](docs/项目配置Protobuf存储说明.md)。

## 本地开发

准备 .NET 10 SDK、Node.js/npm 和可用数据库。在仓库根目录打开解决方案；主配置位于 `src/IPC.Gateway.WebHost/appsettings.json`，生产配置参考同目录的示例文件。

```powershell
dotnet restore IPC.Gateway.slnx
Push-Location src/IPC.Gateway.Web
npm ci
npm run build
Pop-Location
dotnet build IPC.Gateway.slnx --no-restore
dotnet run --project src/IPC.Gateway.WebHost/IPC.Gateway.WebHost.csproj
```

访问地址以 WebHost 输出为准，常用地址为 `http://localhost:5184`。前端热更新开发在 `src/IPC.Gateway.Web` 执行 `npm run dev`，默认端口 5173。
首次管理员账号和生产密钥需要通过现场配置提供；仓库不提供可通用于生产部署的固定密码。

## 数据库加密

当前系统支持json中密文展示数据库密码，数据库密码加密方式如下

在项目根目录执行：dotnet run --project "src/IPC.Gateway.Maintenance/IPC.Gateway.Maintenance.csproj" -- encrypt-database-password。输入密码明文回车，输出密文。

## 打包、部署和卸载

双机热备使用三票多数派。A、B 各运行一个网关服务，进程内同时承担业务与仲裁；C 运行独立见证服务。在 A、B 网页的“系统 → 高可用”登记身份并完成配对。跨平台安装与故障验收见[三节点热备部署与验收](docs/三节点热备部署与验收.md)。

| 场景                 | 中文入口                                                                                |
| -------------------- | --------------------------------------------------------------------------------------- |
| 生成安装/升级 ZIP    | [生成安装升级包](script/windows/生成安装升级包.ps1)                                     |
| 生成可选驱动 ZIP     | [生成可选网口驱动包](script/windows/生成可选网口驱动包.ps1)                             |
| Windows 服务         | [安装](script/windows/安装Windows服务.ps1) / [卸载](script/windows/卸载Windows服务.ps1) |
| Windows 离线升级     | [执行离线升级](script/windows/执行离线升级.ps1)                                         |
| Linux systemd        | [发布](script/linux/发布Linux服务.sh) / [卸载](script/linux/卸载Linux服务.sh)           |
| Docker，Windows 终端 | [发布](script/docker/发布Docker.ps1) / [卸载](script/docker/卸载Docker.ps1)             |
| Docker，Linux 终端   | [发布](script/docker/发布Docker.sh) / [卸载](script/docker/卸载Docker.sh)               |

Windows 上打包示例：

```powershell
& .\script\windows\生成安装升级包.ps1 -PackageType Install -RuntimeIdentifier win-x64
& .\script\windows\生成安装升级包.ps1 -PackageType Upgrade -RuntimeIdentifier linux-x64
```

默认产物在 `artifacts/packages`。整个仓库换盘或改名后可以继续打包；单独移动打包脚本时，传入 `RepositoryRoot` 指向包含 `src` 的源码根目录。
运行目标机需要 ASP.NET Core Runtime 10；Docker 镜像自行包含运行环境。详细操作见 [发布部署指南](docs/发布部署指南.md)。

| 环境          | 更新方式                                                      |
| ------------- | ------------------------------------------------------------- |
| Windows 服务  | 网页上传 ZIP、校验、准备升级、执行并重启，支持程序回滚点      |
| Linux systemd | 目标平台 ZIP 解压后用发布脚本人工更新，当前没有网页一键执行器 |
| Docker        | 发布新镜像并重建容器，保留配置与数据卷                        |

卸载默认保留数据。Windows 升级包保留最新 1 个、程序回滚点只保留最新 1 个；程序回滚不回滚数据库。

### 首次部署与登录注意事项

1. **生产环境必须配置认证密钥。** Windows 服务使用 `Production` 环境，需要在正式程序目录的 `appsettings.Production.json` 中配置 `Gateway.Auth.Secret`，或通过 `Gateway__Auth__Secret` 环境变量提供。密钥应为至少 **32 个字符的随机值**，不能留空或使用默认占位值；否则认证接口会抛出异常并返回 HTTP 500。仅将 `appsettings.json` 复制为生产配置，不能保证这些必填项已配置；`appsettings.Production.example.json` 只是参考文件，不会自动加载。数据库中尚无管理员、需要首次创建账号时，还必须配置 `Gateway.Auth.BootstrapAdminPassword`。认证密钥不是登录密码，设置后应在后续更新中保留，不能将现场密钥写入仓库。修改配置后需重启服务。
2. **显示首页不一定表示登录验证成功。** 浏览器可能保存了以前的登录标记，当前前端会先显示首页，再向后台验证会话；如果认证接口返回 HTTP 500，页面可能停留在首页外壳并显示错误。应先修复后台配置、重启服务，再用无痕窗口访问，或清除该站点的缓存和登录状态后重新登录。清理浏览器缓存本身不能解决后台 HTTP 500。

## 运维入口与当前边界

- `/health/live`：进程存活；`/health/ready`：运行就绪；`/metrics`：按现场权限开放的运行指标。
- 采集、规则、历史、MQTT 等错误可从对应页面、审计日志和售后快照定位。
- SSE 向浏览器发送最新状态，避免后台标签页积压；中间值的长期保存由历史模块承担。
- 已有西门子仿真场景同时读取 1500 点位的验证记录；实际容量取决于协议、PLC、周期、点位类型和硬件，截图中的 1500 点为展示假数据。
- 双机热备运行时，业务接管需要取得三票中的至少两票。现场验收应覆盖业务数据库、仲裁节点和稳定访问地址的可用性。

## 开发文档

从 [文档导航](docs/文档导航.md) 查看全部中文资料。开发前阅读 [开发指南](docs/开发指南.md)，发布前阅读 [生产配置基线](docs/生产配置基线.md) 和 [发布验收清单](docs/发布验收清单.md)。

已将json文件优化为protobuf文件，实测1500点位空间占用率降低75%。
