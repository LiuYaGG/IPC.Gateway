# 横河 FA-M3 PC Link 以太网采集

在设备管理中选择 **Yokogawa FA-M3 PC Link (ASCII / Binary)**。`native.yokogawa-fam3` 同时支持 TCP 和 UDP，两种传输都可以选择 ASCII 或 Binary。已有设备未设置报文格式时继续使用 Binary。

## 接口怎么配置

主机填以太网模块的 IP，CPU No. 填目标 CPU 的槽号 1–4，端口及报文格式要与模块设置相符。以 F3LE11-0T 为例，条件开关 1 为 OFF 时，12289 使用 ASCII，12291 使用 Binary；开关为 ON 时，两者对调。F3LE01-5T/-0T 的 12289 端口格式由模块开关决定。UDP 需通过单点读取确认 CPU 有实际响应。PLC 启用写保护时，写命令会被控制器拒绝。[横河《Ethernet Interface Module》，A5.2–A5.5](https://web-material3.yokogawa.com/IM34M06H24-01E.us.pdf)

## 地址和类型

| 区域 | 网关类型 | 例子 |
| --- | --- | --- |
| 输入 X，输出 Y，内部 I，共享 E，特殊 M，链接 L，定时器触点 TU，计数器触点 CU | Bool、BoolArray | `X00217`、`I1`、`TU2`。X 只读，X/Y 的数组须在同一槽的有效端子范围内。 |
| 数据 D、文件 B、共享 R、链接 W | Int16、UInt16、Int32、UInt32、Float、Int64、UInt64、Double 及其数组 | `D100` 作为 UInt32 占 D100 和 D101。`B10` 作为 FloatArray，元素偏移 1，从 B12 开始。 |
| 索引 V、特殊 Z，定时器 TS/TP/TI，计数器 CS/CP/CI | Int16、UInt16 及其数组 | `TP1`、`CP1`。TS 和 CS 预设值只读。 |

可用的区域、编号和写权限取决于 CPU 型号。网关可将多个原生字解释为项目声明的多字数据，必须与 PLC 程序的内存布局对应。多字整数和 IEEE 浮点采用低字在低地址、高字在高地址，单个传输字内先传高字节。一次数据命令最多传输 256 个离散位或 64 个原生字，因此 32 位数组每次最多 32 个元素，64 位数组最多 16 个元素。[横河《Sequence CPU Instruction Manual – Instructions》，1.4–1.7、3.3](https://web-material3.yokogawa.com/IM34M06P12-03E.us.pdf)

## 现场核对

下例使用 CPU 3。报文末尾的 `\r\n` 代表两个实际字节 `0D 0A`。ASCII 命令使用十进制点数，字值使用连续的四位十六进制数。

| 操作 | 请求 | 响应示例 |
| --- | --- | --- |
| 读 D123、D124 | `03WRDD00123,02\r\n` | `13OK8000FFFF\r\n` |
| 写 D12、D13 为 1、−2 | `03WWRD00012,02,0001FFFE\r\n` | `13OK\r\n` |
| 读 I5–I7 | `03BRDI00005,003\r\n` | `13OK101\r\n` |
| 写 M1–M3 为开、关、开 | `03BWRM00001,003,101\r\n` | `13OK\r\n` |

批读会合并同一区域连续或重叠的地址。遇到地址错误时，网关在本轮回查预算内拆分定位，并保留已读到的正常点。例如 `13ER0301WRD\r\n` 表示字读取发生 ER03，详细码为 01。CPU 超时、报文 CPU 编号不匹配、缺少 CRLF 或结果长度异常，均按设备或通信问题处理。[横河《Personal Computer Link Command》，第 2、3 章](https://web-material3.yokogawa.com/IM_34M6P41-01E.us.pdf)

驱动覆盖上述数据区的连续位、字读写和网关批读。特殊模块缓冲区、随机读写命令、监视器注册和程序操作不在本驱动范围内。Windows 本机回环已核对 ASCII TCP/UDP 各 21 组请求响应和 Binary 默认模式的多字报文。尚未在横河实机验证。
