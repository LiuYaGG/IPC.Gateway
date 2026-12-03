**在线演示（使用模拟数据，无需连接 PLC）** · [IPC Gateway 演示系统](https://liuyagg.github.io/IPC-Gateway-Demo/)

**项目交流/技术支持**：Q 2673904969。

**教程请关注微信公众号**：.NET开源码农

# IPC Gateway 工业边缘网关

IPC Gateway 面向制造业现场，连接 PLC、仪表、机器人和上位系统，将实时采集、数据处理、规则与脚本、MQTT 和 OPC UA 发布、历史查询及运维管理集中到一个 Web 系统中。智能助手可接入内网或云端模型，帮助查询现场数据、排查异常和准备配置变更。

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

- **多协议采集。** 支持可选协议插件、批读优化、坏点隔离和掉线恢复探测。采集诊断可查看慢点和批读影响范围，协议诊断可测试现场连接。
- **现场数据处理。** 支持数据清洗、规则编排、自定义 C# 脚本和 ONNX 推理。点位曲线、报警和审计记录可回查。
- **智能运维。** 可用自然语言查询采集、历史、报警和配置，准备脚本、规则、点表导入和设备诊断操作。
- **统一发布与运维。** 支持 MQTT、Sparkplug B、OPC UA 和 Web API，并提供双机热备、防双主仲裁、代理统一入口与 ZIP 网页升级。

## 智能助手

在「系统 → 大模型配置」设置模型，再到「运行 → 智能助手」使用。可选 DeepSeek、通义千问、豆包、Kimi、GLM、OpenAI、Claude、Gemini 等云端预设，也可接入 Ollama、vLLM、LM Studio、llama.cpp 和自定义兼容服务。策略可分别设置诊断和报警的默认、备用模型，也可开启通用问答。深度思考、智能搜索、工具调用和文件读取取决于所选模型及其接口能力。

| 使用场景 | 可用能力 |
| --- | --- |
| 查询与排查 | 查询通道、设备、分组、标签、实时值、历史趋势、报警、审计和各模块状态。可分析慢点排行、批读耗时及短时采集跟踪结果，也可引用知识库。 |
| 网关操作 | 准备设备、分组、点位和规则配置变更，执行连接测试、单点读取或批读。有诊断写入权限时可确认单点写入。操作卡列出目标、参数和预计变更，执行后可查看结果。 |
| 脚本生成 | 生成数据库写入、点位联动和值处理三类 C# 草稿。数据库和联动脚本可按值变化、固定周期或手动触发，值处理脚本供规则和清洗调用。可使用 `Now`、`UtcNow`、触发值、采样时间及质量。源码按配置名称引用数据库写入目标，按完整名称路径引用点位。草稿经过编译校验再确认保存，新脚本默认停用。也可管理脚本数据库连接和写入目标。 |
| 点表导入 | 上传 Excel 或 CSV，由模型按要求选择表格和整理列，网关执行点表预检并展示导入预览，可导入直属点位、现有分组或随新建设备导入。XLSX 需选用支持原文件的模型或已安装的 Excel MCP 工具。 |
| 图表与报表 | 将点位历史或报警记录生成 Excel、CSV、PNG。工作簿可按点位分工作表，并包含可编辑的折线、柱状或饼图。可从对话附件下载生成结果，其他格式可接入外部生成器。 |
| 会话与工具 | 支持流式回复、工具进度、追问后继续、浏览器提醒及自动报警摘要。可接入授权的远程 MCP 服务、在线安装或离线导入 Excel MCP，切换模型时显示匹配的工具。 |

助手沿用当前账号的查看、编辑及执行权限。大模型连接凭据在业务配置库加密保存。已保存会话和有效附件可通过共享业务库在主备切换后继续访问。自动报警摘要、安装的 MCP 工具和知识库按节点管理。配置步骤见 [大模型接入与运行](docs/开发指南.md#大模型接入与运行)。

## 系统能力

| 模块 | 当前能力 |
| --- | --- |
| 设备与标签 | 通道、设备、分组、标签和设备模板。支持点表上线前检查、批量导入导出、读写权限及标签、分组、设备三级采集周期。 |
| 采集与诊断 | 固定采集节拍、按协议批读、坏点隔离、恢复探测和按设备排队写入。可查看采集延迟、慢点排行和批读影响范围，或独立测试设备连接、单点读写、批读及通信报文。 |
| 数据类型与清洗 | 按协议配置标量、字符串和数组，可查看原始值、当前值及完整值。支持缩放、单位转换、死区、毛刺和重复值过滤、枚举映射、采样及聚合。 |
| 规则引擎 | 条件、组合、窗口计算、无变化超时等流程节点，支持调试和历史回放。可配置 MQTT、邮件、Webhook 等动作及报警历史。自动恢复的报警支持自动闭环。 |
| 脚本与模型 | C# 数据库写入、点位联动及可发布的值处理脚本。另有本地 ONNX 推理、模型关联标签和节点。 |
| 对外服务 | MQTT 离线待发队列、Sparkplug B、Web API 和 OPC UA Server。OPC UA 支持安全模式和策略选择、标签浏览、订阅及权限读写。可使用反向代理发布统一业务入口。 |
| 运行监控 | 大屏、运行总览、设备拓扑、健康检查和指标。拓扑同时展示南向采集与北向服务的状态，按通道汇总设备和点位。 |
| 历史与审计 | 点位历史按路径和时间查询，支持热数据分卷、数值点位多曲线、按条件查询报警、当页 Excel 导出和操作审计。历史库提供冷热分层、压缩及保留策略。 |
| 安全与升级 | 角色和操作权限、登录保护、高危操作二次验证、驱动签名及强制验签。Windows 和符合安装条件的 Linux 服务可通过网页执行 ZIP 升级。 |
| 高可用 | 两台业务网关加一个见证成员，支持预检、计划切换、维护模式和切换记录。满足条件时可人工灾难接管。 |
| 界面体验 | 支持中英文切换并记忆、表格分页、列宽调整、固定操作列与保持已打开页面状态。 |

## 系统界面

以下截图均由实际前端渲染，使用独立的演示设备、点位、历史数据和模拟模型回复。截图中的数值、报警和操作结果仅用于展示。详见 [截图说明](docs/截图与演示数据说明.md)。

### 智能助手对话

从对话查看网关查询结果、证据和生成的文件。

![智能助手对话，演示数据](docs/图片/智能助手对话.png)

### 智能助手操作确认

确认卡展示脚本触发条件和待保存的 C# 源码。

![智能助手脚本操作确认，演示数据](docs/图片/智能助手操作确认.png)

### 大模型配置

管理内网或云端模型连接、默认和备用模型及工具。

![大模型配置，演示数据](docs/图片/大模型配置.png)

### 大屏总览

设备在线、标签质量、采集趋势、资源使用和核心链路集中展示。

![大屏总览，演示数据](docs/图片/大屏总览.png)

### 设备拓扑

按通道汇总南向采集，并展示 MQTT、OPC UA Server 和 Web API 的状态。

![南向采集与北向服务拓扑，演示数据](docs/图片/设备拓扑.png)

### 设备概览

按通道组织设备，查看协议、连接参数、采集周期和点位健康率。

![设备概览，演示数据](docs/图片/设备概览.png)

### 标签与分组

展示多种数据类型、原始值、当前值及标签质量，设备树保留通道、设备和分组层级。

![设备标签，演示数据](docs/图片/设备标签.png)

### 数组完整值

长字符串与数组可在详情抽屉查看，支持原始值/当前值切换、暂停更新和复制。

![数组完整值详情，演示数据](docs/图片/数组详情.png)

### 点位曲线

同一次查询可比较多个数值点位，曲线以标签命名，支持缩放查看细节。

![点位历史曲线，演示数据](docs/图片/点位曲线.png)

## 结构与数据流

```text
ipc.gateway/
├── src/                       产品源码与前端
│   ├── IPC.Gateway.Core/
│   ├── IPC.Gateway.Ai/
│   ├── IPC.Gateway.Arbiter/
│   ├── IPC.Gateway.DataProcessing/
│   ├── IPC.Gateway.EquipmentEventPlugins/
│   ├── IPC.Gateway.FlowRules/
│   ├── IPC.Gateway.HighAvailability/
│   ├── IPC.Gateway.Inference/
│   ├── IPC.Gateway.LegacyProtocolPlugins/
│   ├── IPC.Gateway.Maintenance/
│   ├── IPC.Gateway.Mqtt/
│   ├── IPC.Gateway.NativePlcPlugins/
│   ├── IPC.Gateway.Scripting/
│   ├── IPC.Gateway.UpdateWorker/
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
    UI --> Assistant[智能助手]
    Assistant -->|按权限查询和准备操作| Web
    Assistant --> Model[内网或云端大模型]
    Assistant --> Tools[已启用的 MCP 工具]
    Assistant -->|会话和附件| Database
```

配置数据库支持 SQL Server、PostgreSQL、MySQL 和 SQLite，保存项目配置、账号权限、审计记录、脚本、模型以及智能助手配置、会话与附件。设备状态、实时点位和最近读取错误保存在内存中，网关重启后等待首次采集。点位历史文件、MQTT 待发队列和节点证书按部署的数据目录持久化。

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
| Linux systemd | 用新版完整包安装 systemd 更新辅助器后，可在网页上传兼容 ZIP、校验并执行升级。[安装要求与平台检查](docs/Linux网页升级与平台兼容检查.md) |
| Docker        | 发布新镜像并重建容器，保留配置与数据卷                        |

卸载默认保留数据。Windows 升级包保留最新 1 个、程序回滚点只保留最新 1 个；程序回滚不回滚数据库。

### 首次部署与登录注意事项

1. **生产环境必须配置认证密钥。** Windows 服务使用 `Production` 环境，需要在正式程序目录的 `appsettings.Production.json` 中配置 `Gateway.Auth.Secret`，或通过 `Gateway__Auth__Secret` 环境变量提供。密钥应为至少 **32 个字符的随机值**，不能留空或使用默认占位值；否则认证接口会抛出异常并返回 HTTP 500。仅将 `appsettings.json` 复制为生产配置，不能保证这些必填项已配置；`appsettings.Production.example.json` 只是参考文件，不会自动加载。数据库中尚无管理员、需要首次创建账号时，还必须配置 `Gateway.Auth.BootstrapAdminPassword`。认证密钥不是登录密码，设置后应在后续更新中保留，不能将现场密钥写入仓库。修改配置后需重启服务。
2. **显示首页不一定表示登录验证成功。** 浏览器可能保存了以前的登录标记，当前前端会先显示首页，再向后台验证会话；如果认证接口返回 HTTP 500，页面可能停留在首页外壳并显示错误。应先修复后台配置、重启服务，再用无痕窗口访问，或清除该站点的缓存和登录状态后重新登录。清理浏览器缓存本身不能解决后台 HTTP 500。

## 运维入口与当前边界

- `/health/live`：进程存活；`/health/ready`：运行就绪；`/metrics`：按现场权限开放的运行指标。
- 采集、规则、历史、MQTT 等错误可从对应页面、审计日志和售后快照定位。
- SSE 向浏览器发送最新状态，避免后台标签页积压；中间值的长期保存由历史模块承担。
- 西门子仿真场景已有同时读取 1500 点位的验证记录。实际容量取决于协议、PLC、周期、点位类型和硬件。
- 正常的主备接管需要取得三票中的至少两票。人工灾难接管需满足现场检查条件并完成二次验证。现场验收应覆盖业务数据库、仲裁节点和稳定访问地址的可用性。

## 开发文档

从 [文档导航](docs/文档导航.md) 查看全部中文资料。开发前阅读 [开发指南](docs/开发指南.md)，发布前阅读 [生产配置基线](docs/生产配置基线.md) 和 [发布验收清单](docs/发布验收清单.md)。

已将json文件优化为protobuf文件，实测1500点位空间占用率降低75%。
