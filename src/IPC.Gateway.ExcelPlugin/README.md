# 智能助手 Excel 插件

此示例插件在网关主机上生成 Excel 工作簿，支持多张工作表、折线图、柱状图和饼图。插件使用 .NET 10 运行时，适配 Windows x64 和 Linux x64。

## 打包与安装

在仓库根目录运行：

```powershell
& './script/windows/生成智能助手Excel插件.ps1'
```

在 `artifacts/ai-plugins` 选择与网关主机系统匹配的 ZIP 包。对应的 `.zip.sha256` 文件第一列是安装时需要填写的 SHA-256 值。

- 在线安装时，把 ZIP 放到可直接下载的公网 HTTPS 地址，并通过可信渠道提供校验值。在「大模型配置 → 工具插件」填写下载地址与校验值。
- 离线现场可以把 ZIP 和校验值带到网关，在同一页面导入本地文件。
- 安装后启用插件，在「检测模型插件能力」卡片中选择已保存的模型，点击「检测能力」。此示例支持原生工具调用和结构化参数两种方式，可同时匹配多个模型。

可以用「把 D0000 和 D0001 最近十分钟的历史记录导出到同一个 Excel，每个点位单独放一个工作表」验证分表。修改模型地址、模型标识或调用能力后，重新检测该模型。双机部署时，在两台网关上分别安装对应平台的插件包并检测模型。

## 插件开发接口

ZIP 根目录的 `plugin.json` 描述插件与模型的匹配条件。以下是 Windows 版本的示例。

```json
{
  "id": "ipc-xlsx",
  "name": "IPC Excel",
  "version": "1.0.0",
  "format": "xlsx",
  "mimeType": "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
  "executable": "IPC.Gateway.ExcelPlugin.exe",
  "runtime": "win-x64",
  "toolCalling": "either"
}
```

`runtime` 与运行网关的系统和架构匹配。`toolCalling` 可设为 `native`、`structured` 或 `either`。可选的 `providerPresets` 和 `protocols` 可进一步限定兼容的模型供应商预设和对话协议。执行文件及其依赖一起打包。

网关把输出扩展名作为第一个命令行参数，将一个 JSON 报表从标准输入送给插件。报表包括 `title`、`sheets` 和 `charts`。工作表包含 `name`、`headers`、`rows`。图表引用工作表与行列的索引从零开始。异步采样的趋势图可通过 `timeColumns` 为每个系列指定独立时间列。

插件从标准输出返回完整文件，诊断信息写到标准错误。返回零表示生成成功。启用的插件由网关服务账号启动，安装包与其校验值应来自可信发布方。
