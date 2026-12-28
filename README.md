# Opcenter.Mcp

通过 **12 个 MCP 工具**，让智能体直接查询 Opcenter 数据、调用 Reading Function、提交 Command，跟踪标准和二开接口的变化。

## 工具速查

|场景|工具|能帮你做什么|
|---|---|---|
|查数据|`opcenter_query`|用 OData 筛选、排序、分页，只返回你选的字段|
|查数据|`opcenter_reading_function`|带参数调用 Reading Function，读取一页结果|
|找接口|`opcenter_search`|按名称或注释搜索标准和二开的实体、Reading Function、Command|
|找接口|`opcenter_describe`|查看参数、必填项、嵌套对象和返回字段|
|提交命令|`opcenter_preview_command`|预览目标、参数和有效期，不提交命令|
|提交命令|`opcenter_execute_command`|用有效的预览发起确认表单，你同意后才提交|
|核对接口|`opcenter_get_metadata`|查看现场发布的 OData 实体、字段、主键和操作|
|核对接口|`opcenter_compare_metadata`|对比本地 DLL 定义与现场发布的接口，定位差异|
|跟踪发布|`opcenter_refresh_catalog`|刷新指定 App 或全部计划内 App 的接口目录，记录变化|
|跟踪发布|`opcenter_catalog_changes`|按 App、类型和时间查看新增、删除或修改的接口和字段|
|检查连接|`opcenter_get_capabilities`|查看运行模式、已加载的 App 和上次检测结果，不访问 OP|
|检查连接|`opcenter_check_connection`|检查指定 App 的认证和元数据，也可以试读最多一条记录|

## 现场调用示例

以 Opcenter 的 `Configuration` 应用为例。接入后可以直接把下面几句话发给智能体。

**查配置域，再查配置项**

> 检查 opcenter 是否处于 Live 模式，试读 Configuration.ConfigurationAppDomain。按 NId 升序列出前 10 个配置域的 Id、NId 和 Name，等我选一个。

> 用我选中的域 Id 作为 ConfigurationAppDomain_Id，调用 Configuration.GetConfigurationKeyList。只列出配置项的 NId、Name 和 Type，不读取配置值。

**预览并提交 Command**

> 预览 Configuration.AddConfigurationAppDomain。NId 和 businessId 填 Line01，Name 填“一号线”，原因填“按上线工单新增一号线配置域”。生成新的 requestId，把环境、账号和参数给我核对，先别提交。

> 用刚才的 PreviewId 发起确认。成功后按 NId 回查 Line01，返回新建的 Id。结果不确定就停止，不要重发。

**在 [MCP 确认表单](https://modelcontextprotocol.io/specification/2025-11-25/client/elicitation) 中同意后会写入现场。** 请先换成已获批准的业务参数。预览 5 分钟内有效，只能使用一次。

**二开发版后查变化**

> 刷新 Configuration 的接口目录，与上次成功刷新的结果对比，列出新增和删除的接口、变更的字段和命令参数。

首次刷新建立基线，默认每 5 分钟刷新一次。仅在现场发现的接口可以查看，调用前还要更新本地 DLL 并重启服务。

## 接入现场 OP

在仓库根目录运行 `./Publish.ps1`（.NET 8，Windows x64），将 `artifacts/server` 复制到部署目录。修改部署目录的 [appsettings.json](src/Opcenter.Mcp/appsettings.json)。

```json
{
  "Opcenter": {
    "Mode": "Live",
    "Server": "https://op.example.invalid",
    "PlantId": "",
    "Username": "<OP账号>",
    "Password": "<OP密码>"
  },
  "Mcp": {
    "Port": 5066,
    "AccessToken": "<MCP_TOKEN>",
    "IncludeStandardContracts": true,
    "Assemblies": []
  }
}
```

- `Server` 只填 HTTPS 主机和端口。路径为 `/sit-svc/Plant01/Application/` 时，`PlantId` 填 `Plant01`，没有工厂段就留空。
- **接入二开**时，把 .NET 6 Web API 主 DLL 放到 `plugins/`，将 `Assemblies` 改为 `["plugins/Production.WebApi.dll"]`，文件名换成自己的。缺少依赖时查看 `/diagnostics/assemblies`。
- `AccessToken` 填独立随机令牌，不加 `Bearer`。同一实例共用 OP 账号，默认开放全部已加载接口，权限由 OP 控制。不要提交含真实凭据的配置。

在部署目录运行 `./Opcenter.Mcp.exe`，确认 [健康检查](http://127.0.0.1:5066/health) 返回 `mode = Live`。

## 连接智能体

服务仅监听本机。在 MCP 客户端添加名为 `opcenter` 的 **Streamable HTTP** 连接，地址为 `http://127.0.0.1:5066/mcp`，请求头为 `Authorization: Bearer <MCP_TOKEN>`。

[Claude Code](https://code.claude.com/docs/en/mcp) 在个人 `~/.claude.json` 的 `mcpServers` 下添加以下条目。[VS Code / GitHub Copilot](https://code.visualstudio.com/docs/agents/reference/mcp-configuration) 则合并到用户级 `mcp.json` 的 `servers` 下。

```json
{
  "opcenter": {
    "type": "http",
    "url": "http://127.0.0.1:5066/mcp",
    "headers": { "Authorization": "Bearer <MCP_TOKEN>" }
  }
}
```

[Codex](https://developers.openai.com/codex/mcp/) 在个人 `~/.codex/config.toml` 中添加以下配置。

```toml
[mcp_servers.opcenter]
url = "http://127.0.0.1:5066/mcp"
http_headers = { Authorization = "Bearer <MCP_TOKEN>" }
tool_timeout_sec = 180
```
