# MTConnect 观测序列采集

安装可选原生驱动插件，在设备管理中选择 MTConnect Agent (XML)。按 Agent 的 HTTP 或 HTTPS 地址填写主机、端口和路径，点位地址使用 probe 返回的 dataItemId。采集来源是具备该接口的设备或独立 Agent。

| 观测读取模式 | 用途 | 数据行为 |
| --- | --- | --- |
| Current（默认） | 设备看板、按时采样 | 每次批读获取一份 current，提取本次快照。两个采样周期之间来回变化的状态可能看不到。 |
| Sample | 需要保留加工状态、报警或读数的中间变化 | 首次订阅使用 current 给点位赋初值，之后按 nextSequence 连续拉取 sample，每页最多 512 条。每个匹配观测单独进入网关订阅队列。 |

例如 Agent 的 `execution` 数据项连续上报 ACTIVE、INTERRUPTED、ACTIVE。选择 Sample 后，即使三个事件处在同一页，也会按设备序号交付三次更新。多个组件的观测在 XML 内按组件分组，驱动在交付前恢复全局序号顺序。网页、历史、MQTT 和死区规则各自仍有采样、合并或过滤设置。协议诊断中的单点读、批读始终提供 current 快照，可用于核对当前值。

在点位地址后加 `@sequence` 并选 UInt64 可查看序号，加 `@timestamp` 并选 String 可查看设备源时间。条件的级别、原生代码和完整 XML 分别使用 `@level`、`@nativeCode` 和 `@xml`。Sample 模式的一次通知对应单个观测，Current 可以包含设备当前的多条并发条件。

当采集落后到 Agent 缓冲区已覆盖所需序号时，驱动给现有监测项发送一次“观测序列不连续”提示，并从最早仍保留的观测继续。Agent 重启改变 instanceId 后同样重新定位。老实例或已覆盖的历史观测只能从外部历史存储找回。在 Agent 仍运行的同一订阅内，增加点位会初始化新增点的当前值，并保留原有点位的游标。网关自身重启或设备重新连接建立全新订阅，从该次 current 快照开始。

现场可用 Agent 的缓冲深度、事件速率和网关查询间隔估算可容忍的滞后时间。[MTConnect Agent 请求和序列规范](https://docs.mtconnect.org/MBSD_MTConnect_Part_1_2-5-0.pdf)
