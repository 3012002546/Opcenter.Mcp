# Opcenter.Mcp

**12 个 MCP 工具**，让智能体直接查 Opcenter 数据、调用 Reading Function 和受控提交 Command。现场发布二开接口后，刷新目录就能发现。契约信息足够时，无需部署项目 DLL。

## 工具速查

|场景|工具|能帮你做什么|
|---|---|---|
|查数据|`opcenter_query`|用 OData 筛选、多字段排序、分页，展开一层导航并裁剪字段|
|查数据|`opcenter_reading_function`|带参数调用 Reading Function，读取一页结果|
|找接口|`opcenter_search`|按 App、类型、中英文关键词或部分名称查找接口，查看来源和可用状态|
|找接口|`opcenter_describe`|查看必填项、嵌套结构、导航、差异和 JSON 参数示例|
|提交命令|`opcenter_preview_command`|预览目标、参数和有效期，不提交命令|
|提交命令|`opcenter_execute_command`|用有效的预览发起确认表单，你同意后才提交|
|核对接口|`opcenter_get_metadata`|查看现场发布的 OData 实体、字段、主键和操作|
|核对接口|`opcenter_compare_metadata`|对比 SDK、可选项目 DLL 和现场发布的定义|
|跟踪发布|`opcenter_refresh_catalog`|刷新指定 App 或全部计划内 App 的接口目录，记录变化|
|跟踪发布|`opcenter_catalog_changes`|按 App、类型和时间查看新增、删除或修改的接口和字段|
|检查连接|`opcenter_get_capabilities`|查看运行模式、已发现的 App、接口数量、加载状态和上次检测结果，不访问 OP|
|检查连接|`opcenter_check_connection`|检查指定 App 的认证和元数据，也可以试读最多一条记录|

## 现场调用示例

**查物料和扩展属性**

> 用 opcenter 检查 Live 连接，在 Material 应用里搜“物料”。查看 Material.Material 的字段和导航，按 NId 升序、Revision 降序查前 5 条，带出属性编号和 Facet 的 Id。

对应的 `opcenter_query` 工具参数如下。

```json
{
  "target": "Material.Material",
  "query": {
    "select": ["Id", "NId", "Revision"],
    "orderBy": "NId asc,Revision desc",
    "top": 5,
    "count": true,
    "expand": [
      { "name": "Properties", "select": ["NId"], "top": 2 },
      { "name": "Facets", "select": ["Id"], "top": 1 }
    ]
  }
}
```

每次取一页，主表最多 100 条、32 个字段，支持最多 4 个导航，每个导航最多 50 条、16 个字段。返回过大时缩小范围。

**调用 Reading Function**

> 用第一条物料的 Id 作为 EntityId，调用 HazardAndSafety.RF_GetHazardAndSafetyConfigurationsOfMaterial，只返回 Configurations，最多一条。

首页省略 `$skip=0`。Reading Function 翻页时请同时传 `skip` 和 `orderBy`，例如 `{"select":["NId"],"top":10,"skip":10,"orderBy":"NId asc"}`。部分 OP 函数会拒绝没有排序的 `$skip`。

如果 OP 只声明返回 `IQueryable`，`opcenter_describe` 会用 `outputSource=local` 标出本地补充的字段。若为 `unspecified`，请根据项目文档明确指定列名，禁止用 `*`。

**预览并提交 Command**

> 预览 Configuration.AddConfigurationAppDomain。NId 和 businessId 填 Line01，Name 填“一号线”，原因填“按上线工单新增一号线配置域”。生成新的 requestId，把环境、账号和参数给我核对，先别提交。

> 用刚才的 PreviewId 发起确认。成功后按 NId 回查 Line01，返回新建的 Id。结果不确定就停止，不要重发。

**在 [MCP 确认表单](https://modelcontextprotocol.io/specification/2025-11-25/client/elicitation) 中同意后会写入现场。** 请先换成已获批准的业务参数。预览 5 分钟内有效，只能使用一次。提交前会重新核对现场版本，声明缺失、冲突或变更时停止提交。客户端需支持表单确认。JSON 示例只用于了解结构。

**二开发版后查变化**

> 刷新 Configuration 的接口目录，与上次成功刷新的结果对比，列出新增和删除的接口、变更的字段和命令参数。

首次刷新建立基线，之后默认每 5 分钟检查一次，历史保留 30 天。发布流水线也可向 `POST /management/discovery/refresh` 发送 `{"apps":["Material"]}` 或 `{"all":true}`。刷新失败时旧目录标为 `stale`，仅供查看。

## 接入现场 OP

先把 [Opcenter.Sdk 0.2.0-alpha.1](https://github.com/3012002546/Opcenter.Sdk/releases/tag/v0.2.0-alpha.1) 的核心 `.nupkg` 放入仓库的 `artifacts/`，已配置对应包源可跳过。再在仓库根目录运行 `./Publish.ps1`（.NET 8，Windows x64），将 `artifacts/server` 复制到 MCP 服务器。修改部署目录的 [appsettings.json](src/Opcenter.Mcp/appsettings.json)。下面假设 OP 与 MCP 部署在同一台服务器。

```json
{
  "Opcenter": {
    "Mode": "Live",
    "Server": "http://localhost",
    "PlantId": "",
    "Username": "<OP账号>",
    "Password": "<OP密码>"
  },
  "Mcp": {
    "Port": 5066,
    "AccessToken": "<MCP_TOKEN>",
    "IncludeStandardContracts": true,
    "Assemblies": []
  },
  "Discovery": {
    "LoadMode": "All",
    "Apps": [],
    "RefreshIntervalMinutes": 5,
    "ChangeHistoryDays": 30
  }
}
```

- `Opcenter.Server` 是 MCP 访问 OP 的地址。分开部署时改成 OP 的地址，例如 `https://op.example.com`，可带端口。路径为 `/sit-svc/Plant01/Application/` 时，`PlantId` 填 `Plant01`，没有工厂段就留空。
- `All` 从解决方案的 `$openapi` 发现 App。仅发布查询的 App 可补入 `Apps`，或搜索时指定 `app`。`Specified` 只加载 `Apps` 中的应用，`OnDemand` 在首次指定 App 时加载。旧配置未写 `LoadMode` 时，`Apps` 为空用 `All`，否则用 `Specified`。
- **可选 DLL** 用于补充中文注释、返回字段和本地对比。把 .NET 6 Web API 主 DLL 放到 `plugins/`，将 `Assemblies` 改为 `["plugins/Production.WebApi.dll"]`，文件名换成自己的。缺少依赖时查看 `/diagnostics/assemblies`。
- `AccessToken` 填独立随机令牌，不加 `Bearer`。同一实例共用 OP 账号，默认开放所有可用接口，权限由 OP 控制。不要提交含真实凭据的配置。

### 部署方式（二选一）

- **IIS**　安装 .NET 8 Hosting Bundle，新建一个独立站点和应用程序池（无托管代码、64 位），指向发布目录。绑定“全部未分配”和端口 `5066`，保留发布的 `web.config`。端口由 IIS 控制，无需反向代理。为 `Mcp.AuditDirectory` 指定站点目录外的绝对路径，给应用池身份授予该目录的修改权限。
- **独立运行**　在部署目录启动 `./Opcenter.Mcp.exe`。服务监听 `0.0.0.0`，端口由 `Mcp.Port` 控制，默认 `5066`。

防火墙只向需要访问的内网开放服务端口。HTTP 适合隔离联调，正式环境建议两端使用 HTTPS。默认 `Offline` 无需令牌，可查接口目录，不连接 OP。

**排查问题**　Live 模式下，以下接口与 MCP 共用令牌。用 `GET /diagnostics/discovery` 查看各 App 的刷新状态，`GET /diagnostics/discovery/changes` 查看差异，`GET /diagnostics/calls?take=20` 查看最近调用的耗时和结果。调用摘要仅在内存中保留最近 100 条，不含参数和返回数据。业务调用的审计与命令收据保存在审计目录。

## 连接智能体

在客户端访问 `http://<MCP服务器IP>:5066/health` 查看运行模式，再添加 **Streamable HTTP** 连接 `http://<MCP服务器IP>:5066/mcp`。同机调用可填 `localhost`。Live 模式需发送 `Authorization: Bearer <MCP_TOKEN>`。以下示例使用 IIS 的 HTTPS 域名。

[Claude Code](https://code.claude.com/docs/en/mcp) 在个人 `~/.claude.json` 的 `mcpServers` 下添加以下条目。[VS Code / GitHub Copilot](https://code.visualstudio.com/docs/agents/reference/mcp-configuration) 则合并到用户级 `mcp.json` 的 `servers` 下。

```json
{
  "opcenter": {
    "type": "http",
    "url": "https://mcp.example.com/mcp",
    "headers": { "Authorization": "Bearer <MCP_TOKEN>" }
  }
}
```

[Codex](https://developers.openai.com/codex/mcp/) 在个人 `~/.codex/config.toml` 中添加以下配置。

```toml
[mcp_servers.opcenter]
url = "https://mcp.example.com/mcp"
http_headers = { Authorization = "Bearer <MCP_TOKEN>" }
tool_timeout_sec = 180
```
