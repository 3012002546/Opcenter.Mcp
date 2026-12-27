# Opcenter.Mcp

**项目事实：** Opcenter.Mcp 是独立运行的 .NET 8 ASP.NET Core Web API。Codex 通过 [MCP Streamable HTTP](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports) 访问本机 `http://127.0.0.1:5066/mcp`。现有 .NET 6 项目继续使用 `Opcenter.Sdk`，可直接提供编译好的 Web API 主 DLL。业务服务无需引用 MCP、升级框架或启动额外的子进程。

```text
Codex ──HTTP /mcp──▶ Opcenter.Mcp (.NET 8) ──Opcenter.Sdk──▶ Opcenter
                         │
                         ├── SDK 标准契约
                         └── plugins/ 下配置的项目契约 (.NET 6 / .NET 8)
```

|模式|用途|访问限制|
|---|---|---|
|`Offline`（默认）|查看能力、搜索、描述契约和本地预览，核对程序集加载结果|所有远程调用关闭|
|`Demo`|使用 .NET 6 示例 DLL 演示查询、读取函数、命令和回查|内存模拟数据，无外部 OP 请求|
|`Live`|用一个 OP 账号访问一个环境和工厂|本机 Bearer 令牌、OP 账号权限、命令确认|

## 快速体验

### 1. 准备构建环境

从包含 `Opcenter.Mcp.slnx` 的目录执行以下 PowerShell 7 命令。使用能构建 `net8.0`、`net6.0` 的 .NET SDK。脚本直接构建项目，无需打开解决方案。MCP 以独立 Web API 运行。

服务和示例使用 [Opcenter.Sdk 0.1.0-alpha.8](https://github.com/3012002546/Opcenter.Sdk/releases/tag/v0.1.0-alpha.8)。若 NuGet 源中没有此版本，可用以下命令下载核心包。`Directory.Build.props` 会将 `artifacts/` 加入还原源。构建 MCP 无需 SqlSugar 包。

```powershell
New-Item -ItemType Directory -Force -Path ./artifacts | Out-Null
$package = 'Opcenter.Sdk.0.1.0-alpha.8.nupkg'
Invoke-WebRequest "https://github.com/3012002546/Opcenter.Sdk/releases/download/v0.1.0-alpha.8/$package" -OutFile "./artifacts/$package"
```

若两个源码目录同级，可直接在 MCP 目录执行以下命令生成所需的本地 SDK 包。

```powershell
dotnet pack ../Opcenter.Sdk/Opcenter.Sdk.csproj -c Release -o ./artifacts
```

|路径|职责|
|---|---|
|[src/Opcenter.Mcp](src/Opcenter.Mcp/Program.cs)|.NET 8 MCP 服务入口，使用 `ModelContextProtocol.AspNetCore` 处理协议、会话与表单|
|[samples/Factory.WebApi](samples/Factory.WebApi/Program.cs)|.NET 6 业务 Web API，包含 Controller、实体、视图、读取函数和命令|
|[Publish.ps1](Publish.ps1)|发布 Windows x64 自包含目录，可选编译并复制示例 DLL|
|[tests](tests/OpcenterTests.cs)|xUnit 契约加载、工具调用与命令保护测试|

### 2. 启动演示服务

```powershell
./Publish.ps1 -IncludeDemo
./artifacts/demo/Opcenter.Mcp.exe --environment Demo
```

[演示配置](src/Opcenter.Mcp/appsettings.Demo.json) 只加载 `plugins/Factory.WebApi.dll`。发布脚本会同时复制可选的 XML 注释。MCP 没有引用示例项目，也无需启动 .NET 6 进程。健康检查应显示 `mode = Demo`，实体 2 个、函数 1 个、命令 1 个。`Factory.OrderView` 是函数输出视图，也支持直接查询 `NId`。示例业务数据仅用于模拟。

### 3. 在 Codex 中连接 Web API

保持上面的 Web API 进程运行。在第二个 PowerShell 窗口检查服务，预期返回 `status = ok`。

```powershell
Invoke-RestMethod http://127.0.0.1:5066/health
```

**配置方式二选一。** 如果以前已经配置过 `factory`，先用 `codex mcp get factory` 核对地址，避免覆盖其他同名服务。这里连接已经运行的 HTTP 服务。

**方式 A · Codex CLI**

```powershell
codex mcp add factory --url http://127.0.0.1:5066/mcp
codex mcp get factory
```

确认 `enabled: true`、`transport: streamable_http` 和上面的 URL。只查看配置还不能证明服务在线。要移除这次添加的配置，可用 `codex mcp remove factory`。

**方式 B · 手动编辑配置**

将以下内容合并到用户配置 `~/.codex/config.toml`（Windows 下为 `$HOME\.codex\config.toml`），或受信任项目的 `.codex/config.toml`。同名配置表只保留一份。详见 [Codex 官方 MCP 配置](https://developers.openai.com/codex/mcp/)。

```toml
[mcp_servers.factory]
url = "http://127.0.0.1:5066/mcp"
tool_timeout_sec = 180
```

重新打开 Codex 会话，输入 `/mcp` 查看 `factory` 和十个 `opcenter_*` 工具。若找不到服务，先检查 Web API 是否仍在运行、端口是否为 5066、配置地址是否带有 `/mcp`。本示例要求 Codex 和服务在同一本机网络环境中。

### 4. 在 Codex 中按顺序调用

以下提示语可逐条复制到同一会话。每个示例下方的 JSON 是工具参数，便于核对 Codex 发出的请求。先确认当前连接的确是本地模拟项目。

> 使用 factory 的 opcenter_search，设置 enabledOnly=true，列出允许调用的入口。再用 opcenter_describe 查看 Factory.Orders 的字段和 Factory.ConfirmOrder 的必填参数。

预期列出 `Factory.Orders`、`Factory.OrderView`、`Factory.FindOrders`、`Factory.ConfirmOrder`。它们共用十个 MCP 工具，无需为每个业务类型单独注册工具。

可先按[连接诊断与契约对比](#连接诊断与契约对比)检查模拟服务发布的字段，再继续调用。

#### A. 用 OData 查询工单

> 用 factory 的 opcenter_query 查询 Factory.Orders。筛选编号以 WO- 开头的工单，只返回 NId 和 IsConfirmed，按 NId 升序，最多 10 条，同时返回总数。

```json
{
  "target": "Factory.Orders",
  "query": {
    "select": ["NId", "IsConfirmed"],
    "filter": "startswith(NId,'WO-')",
    "orderBy": "NId asc",
    "top": 10,
    "count": true
  }
}
```

首次启动时，`rows` 中有 `WO-1001` 和 `WO-1002`，两者的 `IsConfirmed` 均为 `false`，`count` 为 2。模拟处理器支持按 `NId` 等值或前缀筛选、按 `NId` 排序、投影、跳过、限量和计数。未实现的筛选表达式会返回错误。

#### B. 调用 Reading Function

> 调用 factory 的 opcenter_reading_function，目标为 Factory.FindOrders，传入 Prefix 为 WO-，只显示 NId。

```json
{
  "target": "Factory.FindOrders",
  "parameters": { "Prefix": "WO-" },
  "query": { "select": ["NId"], "top": 10 }
}
```

#### C. 预览、确认并回查 Command

**第一步，预览。**

> 只用 factory 的 opcenter_preview_command 预览 Factory.ConfirmOrder。将 Order.NId 和 businessId 都设为 WO-1001，生成新的 UUID 作为 requestId，原因为“本机模拟确认”。展示完整参数、PreviewId 和有效期，等我确认，先不要执行。

```json
{
  "target": "Factory.ConfirmOrder",
  "parameters": { "Order": { "NId": "WO-1001" } },
  "requestId": "21e459b5-770f-4ef4-bbae-c3da9255973e",
  "businessId": "WO-1001",
  "reason": "本机模拟确认"
}
```

示例 UUID 仅用于展示。每个新动作生成新 UUID，同一动作重试保留原值。预览返回 `Enabled: true`、`PreviewId`、`ExpiresUtc` 和实际命令参数，工单状态保持不变。

**第二步，执行。** 核对上一步预览后再发送下一条消息。

> 通过 factory 的 opcenter_execute_command 执行刚才的模拟预览，只使用上一步返回的 PreviewId。让我通过 MCP 表单确认，返回执行收据。如果没有表单或结果未知，请停止，不要重试。

```json
{ "previewId": "<上一步返回的 PreviewId>" }
```

`previewId` 与 `requestId` 不同。预览仅可使用一次，5 分钟内有效。确认表单应显示 `https://factory.invalid`、`demo-operator`、`Factory.ConfirmOrder` 和 `WO-1001`。只在信息一致时勾选确认。取消后不会发送 POST，如需再次操作，使用原请求参数重新预览。客户端没有表单能力时执行会被拒绝，聊天中的同意不能替代表单。

**第三步，回查。**

> 如果收据 Outcome 是 succeeded，用 factory 的 opcenter_query 查询 Factory.Orders，filter 使用 NId eq 'WO-1001'，select 只要 NId 和 IsConfirmed，核对工单状态。

预期返回 `{"NId":"WO-1001","IsConfirmed":true}`。再次执行相同请求时按 UUID 和请求指纹复用原收据。用不同请求再次确认已确认的模拟工单会返回 `rejected` 和业务错误码 `409`，工单不存在时为 `404`。这些是示例约定。重启 Web API 会重置内存工单，历史收据仍保存在 `%LOCALAPPDATA%\Opcenter.Mcp\Demo`。新一轮独立演示使用新的请求 UUID。

### 5. 可选的 PowerShell 联调

以下 PowerShell 7 代码验证两种读取方式。按顺序执行 MCP 初始化、已初始化通知和工具调用，后续请求携带初始化响应的 `Mcp-Session-Id`。命令执行需要能够处理服务器确认请求的客户端，请使用上面的 Codex 示例。

```powershell
$uri = 'http://127.0.0.1:5066/mcp'
$headers = @{ Accept = 'application/json, text/event-stream' }
$init = '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"demo","version":"1.0"}}}'
$ready = '{"jsonrpc":"2.0","method":"notifications/initialized"}'
$call = @'
{
  "jsonrpc": "2.0",
  "id": 2,
  "method": "tools/call",
  "params": {
    "name": "opcenter_reading_function",
    "arguments": {
      "target": "Factory.FindOrders",
      "parameters": { "Prefix": "WO-" },
      "query": { "select": ["NId"], "top": 10 }
    }
  }
}
'@
$http = @{ Uri = $uri; Method = 'Post'; ContentType = 'application/json'; Headers = $headers; TimeoutSec = 10 }
$session = Invoke-WebRequest @http -Body $init
$headers['Mcp-Session-Id'] = $session.Headers['Mcp-Session-Id'][0]
$session.Content
$headers['MCP-Protocol-Version'] = '2025-11-25'
(Invoke-WebRequest @http -Body $ready).StatusCode
(Invoke-WebRequest @http -Body $call).Content
$orders = @'
{
  "jsonrpc": "2.0",
  "id": 3,
  "method": "tools/call",
  "params": {
    "name": "opcenter_query",
    "arguments": {
      "target": "Factory.Orders",
      "query": {
        "select": ["NId", "IsConfirmed"],
        "filter": "startswith(NId,'WO-')",
        "orderBy": "NId asc",
        "top": 10,
        "count": true
      }
    }
  }
}
'@
(Invoke-WebRequest @http -Body $orders).Content
$http.Method = 'Delete'
Invoke-WebRequest @http | Out-Null
```

**项目事实：** 本地示例实测初始化协商为 `2025-11-25`，通知返回 HTTP 202，工具调用返回 HTTP 200 和 `text/event-stream`。读取函数（id 2）的 `data:` 事件中 `result.isError` 为 `false`，`result.structuredContent` 如下。OData 查询（id 3）还包含 `IsConfirmed` 和总数。

```json
{
  "rows": [{ "NId": "WO-1001" }, { "NId": "WO-1002" }],
  "returned": 2,
  "hasNextLink": false,
  "truncated": false
}
```

把 `Prefix` 换成 `MO-`，会只返回 `MO-2001`。参数拼写不正确时，请检查响应中的 `result.isError`，HTTP 200 只表示 MCP 请求已被处理。

## .NET 6 业务 Web API 示例

**项目事实：** [Factory.WebApi.csproj](samples/Factory.WebApi/Factory.WebApi.csproj) 使用 `Microsoft.NET.Sdk.Web`，业务类型和控制器编译到同一个 `Factory.WebApi.dll` 中。二开类型只继承 SDK 的基类，按 `[OpcenterApp]` 声明路由，无需添加 MCP 注解或拆分类库。

|文件|用法|
|---|---|
|[FactoryOrder.cs](samples/Factory.WebApi/Model/Opcenter/FactoryOrder.cs)|`Entity<FactoryOrder>`，用 `[OpcenterApp("Factory", "Orders")]` 指定集合别名|
|[OrderView.cs](samples/Factory.WebApi/Model/Opcenter/OrderView.cs)|`QueryableEntity<OrderView>`，作为读取函数的输出|
|[FindOrders.cs](samples/Factory.WebApi/Model/Opcenter/FindOrders.cs)|`ReadingFunctionBase`，请求参数为 `Prefix`|
|[FactoryCommand.cs](samples/Factory.WebApi/Model/Opcenter/FactoryCommand.cs) 和 [ConfirmOrder.cs](samples/Factory.WebApi/Model/Opcenter/ConfirmOrder.cs)|通过项目中间基类继承 `AppCommandBase`，复用 App 声明，输入为 `Order.NId`|
|[OrdersController.cs](samples/Factory.WebApi/Controllers/OrdersController.cs)|通过 `OpcenterSdk.QueryAsync`、`FindOrders.QueryAsync` 和 `OpcenterSdk.InvokeAsync` 调用这些类型|

### 可选：单独运行示例 Web API

只体验 MCP 时可以跳过本节。安装 ASP.NET Core 6 运行时的开发机可以执行以下命令。

```powershell
dotnet run --project samples/Factory.WebApi/Factory.WebApi.csproj -c Release
```

Windows x64 没有安装该运行时时，可以改用自包含发布。

```powershell
dotnet publish samples/Factory.WebApi/Factory.WebApi.csproj -c Release -r win-x64 --self-contained true -o artifacts/webapi
./artifacts/webapi/Factory.WebApi.exe
```

另开一个 PowerShell 窗口，直接调用业务 Controller。以下操作只修改示例进程内的模拟工单。

```powershell
$url = 'http://127.0.0.1:5067/api/orders'
Invoke-RestMethod $url
Invoke-RestMethod "$url/find?prefix=WO-"
Invoke-RestMethod "$url/confirm" -Method Post -ContentType 'application/json' -Body '{"Order":{"NId":"WO-1001"}}'
Invoke-RestMethod $url
```

首次查询返回 3 张工单，按前缀筛选后返回 2 张。确认后回查 `WO-1001`，`isConfirmed` 为 `true`。再次确认返回 HTTP 409，工单不存在返回 HTTP 404。

**演示边界**　两个进程复用 [DemoOpcenterHandler.cs](shared/DemoOpcenterHandler.cs) 的模拟代码，各自保存内存数据。`5067` 的 Web API 固定使用模拟连接，不能作为现场写入入口。`5066` 的 MCP 通过加载程序集识别类型，调用自身配置的 SDK 连接。MCP 命令仍经过预览、人工确认和审计，回查时请使用同一进程。

## 接入现有 .NET 6 项目

### 直接使用 Web API 主 DLL

**项目事实：** 实体、Command 和 Reading Function 可以继续写在 Web API 中。先只复制主 DLL，再按诊断结果补充契约实际用到的依赖。服务按继承链识别 SDK 基类，沿用 `[OpcenterApp]` 路由，不运行原 Web API 的入口，也不会启动它的 Controller。

下面直接使用 `Factory.WebApi` 的主 DLL 演示。换成自己的项目时，将编译输出路径、DLL 名和 `Assemblies` 同步替换。

```powershell
./Publish.ps1
dotnet build samples/Factory.WebApi/Factory.WebApi.csproj -c Release
$source = 'samples/Factory.WebApi/bin/Release/net6.0'
$dest = 'artifacts/server/plugins/Factory'
New-Item -ItemType Directory -Path $dest -Force | Out-Null
Copy-Item "$source/Factory.WebApi.dll" $dest
```

- **首次部署**只放 `Factory.WebApi.dll`。XML 注释文件可选。无需复制业务项目的配置、密钥、可执行文件、PDB 或宿主已提供的 `Opcenter.Sdk.dll`。
- **按需补齐**契约的中间基类、泛型参数、请求 DTO 或返回字段所在的私有 DLL。放在主 DLL 同一目录，通常无需在 `Assemblies` 里登记这些依赖。有复杂依赖时可一并放入主 DLL 对应的 `.deps.json`，它只描述依赖，无法替代缺失的文件。
- **无关依赖**例如普通 Service 注入的数据库访问对象，无需为它们复制整套应用。无法解析外部基类时，诊断中会包含该类型和缺失文件，便于区分 Controller 与自定义契约基类。

`artifacts/server` 和 `artifacts/demo` 是独立的构建输出目录。部署时将服务目录整体复制到受控位置，在部署副本中维护配置和插件，避免下一次发布覆盖配置。运行自包含版本无需另装 .NET 6 运行时。也可以在安装 ASP.NET Core 8 运行时的开发机上把 DLL 放在 `src/Opcenter.Mcp/plugins/` 并执行 `dotnet run --project src/Opcenter.Mcp`。开发目录中的插件仅复制到本地构建输出。

### 先离线检查

修改服务可执行文件旁的 [appsettings.json](src/Opcenter.Mcp/appsettings.json)。下例保留 SDK 标准目录，同时加载一个 .NET 6 Web API 程序集。

```json
{
  "Opcenter": {
    "Mode": "Offline",
    "Server": "",
    "PlantId": ""
  },
  "Mcp": {
    "Port": 5066,
    "IncludeStandardContracts": true,
    "Assemblies": ["plugins/Factory/Factory.WebApi.dll"]
  }
}
```

先停止占用相同端口的 Demo，再运行 `./artifacts/server/Opcenter.Mcp.exe`。在另一个 PowerShell 窗口检查加载结果。

### 查看加载诊断

`GET /diagnostics/assemblies` 返回本次启动的扫描结果。Offline 和 Demo 可在本机直接访问。Live 使用与 `/mcp` 相同的 Bearer 令牌，`/health` 只提供总体状态和计数。

```powershell
$url = 'http://127.0.0.1:5066/diagnostics/assemblies'
$report = Invoke-RestMethod $url
# Live 模式将上面的调用替换为以下两行，输入 Mcp.AccessToken 的原始值
# $token = Read-Host 'MCP 访问令牌' -MaskInput
# $report = Invoke-RestMethod $url -Headers @{ Authorization = "Bearer $token" }

$report.status
$report.assemblies | Select-Object assembly, file, contractCount
$api = $report.assemblies | Where-Object assembly -eq 'Factory.WebApi'
$api.contracts | Format-Table kind, target, enabled
$api.issues | Format-Table severity, type, target, stage, dependency, message -Wrap
```

|结果|如何处理|
|---|---|
|`contracts`|已注册的入口。Offline 下 `enabled=false` 属于预期，仍可使用 `opcenter_describe` 查看字段。|
|`warning`|外部基类等依赖缺失，无法判定该类型是否为 SDK 契约，已跳过。确认是普通 Controller 时可忽略。若正是要用的二开类型，请补其基类 DLL。|
|`error`|已识别的契约无法完整加载，未注册。`stage` 指示类型、路由、输入或输出阶段。`dependency` 指示当前能定位的缺失文件。类型解析过早失败时 `target` 可能为空。|
|`status`|存在契约加载错误时为 `degraded`。单独的跳过警告不影响 `ok`。两者都不代表现场 OP 已登录。|

**项目事实：** 只复制 `Factory.WebApi.dll` 即可加载 4 个契约，分别为 `Factory.Orders`、`Factory.OrderView`、`Factory.FindOrders` 和 `Factory.ConfirmOrder`，`issues` 为空。可让 Codex 用 `opcenter_search` 搜索 `Factory.`（`enabledOnly=false`），再用 `opcenter_describe` 检查 `Factory.ConfirmOrder` 的 `assembly` 是否为 `Factory.WebApi`。

实际项目如有缺失依赖，请先停止 MCP，把诊断所列的兼容 DLL 放在主 DLL 旁，重启后重新查看 `issues`。仓库内的 `tests/Fixtures/OrdersApi` 仅用于复现依赖缺失，演示服务不需要它。

### 多个二开 DLL

按项目将 `Mcp.Assemblies` 替换为实际文件列表。以下仅为路径示例。

```json
[
  "plugins/BasicData/WtBasicData.dll",
  "plugins/Production/WtProduction.Contracts.dll"
]
```

- 路径相对可执行文件所在目录。只扫描配置列出的 DLL，不扫描 OP 解决方案、整个目录或依赖库。需要发现依赖库里的契约时也把它列入数组。
- 每个主 DLL 使用独立的 [AssemblyLoadContext 和 AssemblyDependencyResolver](https://learn.microsoft.com/en-us/dotnet/core/tutorials/creating-app-with-plugin-support)，共享宿主的 `Opcenter.Sdk`。建议项目使用相同 SDK 版本。独立类库与 Web API 主 DLL 使用相同的注册方式。
- DLL 是在服务进程内执行的受信任代码。限制服务目录、插件和配置的写权限。不得让模型或非受信任用户上传 DLL。更换文件前停止服务，更新后重启。找不到配置的主 DLL、主 DLL 无效、无契约且无扫描问题或有效入口重名时，启动仍会失败，请检查启动日志。
- 本地验证使用了 .NET 6 示例 Web API 和模拟缺失依赖的测试项目。依赖特定宿主初始化、原生库或不兼容框架的业务程序集需要单独验证。必要时将契约抽到业务项目与服务都能加载的类库。

### 自动发现约定

|公开的 C# 类型|识别结果|
|---|---|
|`Entity<T>`、`QueryableEntity<T>`|实体或视图，支持 `[OpcenterApp("Factory", "Orders")]` 指定发布别名|
|`AppCommandBase<T, TRequest, TResponse>`|命令，支持中间基类继承 App 声明|
|`ReadingFunctionBase<T, TRequest, TResponse>`|读取函数，按 SDK 规则绑定输入和输出|
|SDK 标准 App 静态集合|同一实体可在多个 App 下发布|

注册程序集的公开、非抽象、闭合类型需要自身或基类上的 `[OpcenterApp]`，泛型的首参为契约类型自身。不同契约占用同一类别和 `App.Name` 时会报错。反复注册同一程序集只扫描一次。只想加载项目契约时设置 `"IncludeStandardContracts": false` 并仅注册项目程序集。不要在可裁剪发布时移除反射所需的类型和成员。

请求类应提供单个公共构造函数，多个构造函数时显式标注 `[JsonConstructor]`。非可选构造参数表示必填字段。要让模型读取注释，在契约项目开启 `GenerateDocumentationFile`，把同名 XML 放在 DLL 旁。

## 连接已授权的 OP 环境

**项目事实：** `OpcenterSdk.Configure` 使用进程级连接。每个实例只对应一个服务地址、工厂和 OP 身份。Live 和 Demo 默认启用全部成功加载的标准及二开实体、Reading Function 和 Command。`enabled=true` 表示 MCP 可以发起调用，实际执行结果仍取决于 OP 的部署、账号权限和业务校验。Offline 仅支持能力概览、本地目录与预览。

### 在部署目录配置服务

把 `artifacts/server` 整个目录复制到部署位置，编辑 **`Opcenter.Mcp.exe` 同目录的 `appsettings.json`**。账号、密码、访问令牌直接填在该文件里，无需设置这三项的环境变量。下例加载 SDK 标准契约。若要加载二开契约，请在 `Assemblies` 中保留已核对的 DLL 路径。启动前请替换地址和三个凭据占位值。

```json
{
  "Opcenter": {
    "Mode": "Live",
    "Server": "https://op.example.invalid",
    "PlantId": "",
    "Username": "<OP账号>",
    "Password": "<OP密码>"
  },
  "Metadata": { "CacheMinutes": 30 },
  "Mcp": {
    "Port": 5066,
    "AccessToken": "<MCP_TOKEN>",
    "IncludeStandardContracts": true,
    "Assemblies": []
  }
}
```

**升级注意**　旧配置中的 `AllowedEntities`、`AllowedReadingFunctions` 和 `AllowedCommands` 已不再生效，即使保留空数组也不会限制调用。升级前请核对 OP 账号权限和加载的程序集。只读场景请使用 OP 只读账号。修改配置后重启服务。

|配置项|填写内容|
|---|---|
|`Opcenter.Server`|HTTPS 源地址，可含端口，不加 `/sit-svc` 或其他路径|
|`Opcenter.PlantId`|可选。例如 `/sit-svc/Plant01/Application/` 填 `Plant01`，`/sit-svc/Application/` 留空|
|`Opcenter.Username`、`Opcenter.Password`|OP 登录账号和密码，只交给服务端。JSON 字符串中的反斜杠和双引号分别写作 `\\` 和 `\"`|
|`Metadata.CacheMinutes`|元数据缓存分钟数，默认 30，允许 0–1440。设为 0 时每次读取远端|
|`Mcp.AccessToken`|自行生成的独立随机令牌，建议使用 32 个随机字节的十六进制字符串。仅填原始值，使用可打印 ASCII 字符，不含空格或 `Bearer ` 前缀|

Live 模式要求这三项凭据均有值。原先的 `OPCENTER_MCP_USER`、`OPCENTER_MCP_PASSWORD`、`OPCENTER_MCP_ACCESS_TOKEN` 不再读取。Offline 和 Demo 无需凭据。若现场使用独立 OAuth 客户端，额外的客户端认证仍沿用 [Opcenter.Sdk 的配置](https://github.com/3012002546/Opcenter.Sdk/blob/main/README.md)。

**通用规则：** 服务端 JSON 和下方 Codex 用户配置都以明文保存凭据。限制文件读取和修改权限，避免把真实值写进源码模板、项目级配置、日志或共享包。重新发布可能覆盖 `artifacts/server`，请在部署副本维护凭据。升级时保留部署副本的配置文件。

在部署目录运行 `./Opcenter.Mcp.exe`，检查 `/health` 的 `mode` 为 `Live`。健康检查只验证服务启动状态，需实际执行一次获准的只读查询才能核实 OP 登录与权限。

### 配置 Codex 访问令牌

在个人 `~/.codex/config.toml` 中使用 [Codex 的静态 HTTP 请求头](https://developers.openai.com/codex/mcp/)。将 `<MCP_TOKEN>` 替换为服务端 `Mcp.AccessToken` 的相同值，保留请求头中的 `Bearer ` 和后面的一个空格。删除该连接原有的 `bearer_token_env_var`，无需填写 OP 账号或密码。更换令牌后重启服务并重新打开 Codex 会话。

```toml
[mcp_servers.opcenter]
url = "http://127.0.0.1:5066/mcp"
http_headers = { Authorization = "Bearer <MCP_TOKEN>" }
tool_timeout_sec = 180
```

本服务限定 IPv4 本机回环，使用 `127.0.0.1` 作为主机名。如果提供 `Origin`，必须与服务地址一致。Live 模式下 `/health` 允许本机匿名访问，`/mcp`、`/diagnostics/assemblies` 和 `/diagnostics/connection` 要求令牌。持有同一令牌的客户端共用 OP 身份。需要人员隔离时分别运行实例，使用独立端口、凭据、令牌和审计目录。

### 可选的 Windows 服务部署

宿主已接入 [Windows Service 生命周期](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/windows-service?view=aspnetcore-8.0)。先验证前台运行，再从部署目录用管理员 PowerShell 注册。以下命令会修改本机服务配置，只在需要安装时执行。服务账户须具有作为服务登录权限、程序、配置文件及插件读取权限，以及审计目录写权限。

```powershell
$exe = (Resolve-Path ./Opcenter.Mcp.exe).Path
$account = Get-Credential
New-Service -Name 'Opcenter.Mcp' -BinaryPathName ('"' + $exe + '"') -Credential $account -StartupType Automatic
Start-Service -Name 'Opcenter.Mcp'
Invoke-RestMethod http://127.0.0.1:5066/health
```

## 连接诊断与契约对比

**项目事实：** `/health` 检查本机进程和加载结果。`opcenter_get_capabilities` 列出模式、程序集计数、App、功能开关和最近一次显式检测，不主动登录 OP。Live 初始状态为 `NotChecked`，检测后为 `Verified` 或 `Failed`，30 分钟后显示 `Expired`。状态仅对应返回的 App 和可选实体。Offline 和 Demo 始终显示对应模式。

### 通过 HTTP 检测连接

```powershell
# Demo
Invoke-RestMethod 'http://127.0.0.1:5066/diagnostics/connection?app=Factory&entity=Orders'

# Live，按已授权的 App 和发布集合名替换 Material
$token = Read-Host 'MCP 访问令牌' -MaskInput
Invoke-RestMethod 'http://127.0.0.1:5066/diagnostics/connection?app=Material&entity=Material' -Headers @{ Authorization = "Bearer $token" }
```

`opcenter_check_connection` 和上述 GET 使用相同逻辑。仅传 `app` 时获取令牌并实时读取 `$metadata`，令牌可复用。指定 `entity` 后再试读 `$top=1`，报告返回条数和各阶段耗时，不返回记录内容。Demo 跳过令牌步骤。HTTP 200 表示成功，400 表示参数或模式不适用，401 表示 MCP 令牌无效，502 表示上游检测失败，查看 `failure`。检测独立于下方缓存。

### 在 Codex 中核对现场字段

> 使用 factory 的 opcenter_get_capabilities 确认模式为 Demo，再用 opcenter_check_connection 检测 Factory 的 Orders。用 opcenter_get_metadata 查 Id 和 NId，然后用 opcenter_compare_metadata 列出本地和远端的差异。把无法判断的字段单独列出，不执行命令。

各工具参数独立传入。此处将 App 和发布名分开传，普通查询仍使用完整的 `target`，例如 `Factory.Orders`。

|工具|调用参数|
|---|---|
|`opcenter_get_capabilities`|`{}`|
|`opcenter_check_connection`|`{"app":"Factory","entity":"Orders"}`|
|`opcenter_get_metadata` 列集合|`{"app":"Factory","skip":0,"take":30}`|
|`opcenter_get_metadata` 查字段|`{"app":"Factory","entity":"Orders","fields":["Id","NId"],"refresh":true}`|
|`opcenter_get_metadata` 查函数声明|`{"app":"Factory","section":"functions"}`|
|`opcenter_compare_metadata` 实体详情|`{"app":"Factory","entity":"Orders"}`|
|`opcenter_compare_metadata` 读取函数详情|`{"app":"Factory","kind":"function","entity":"FindOrders"}`|
|`opcenter_compare_metadata` 命令概览|`{"app":"Factory","kind":"command"}`|

- 元数据的 `section` 可选 `entities`（默认）、`types`、`complex`、`enums`、`functions`、`actions`。仅在默认分区指定 `entity`，可按精确名称筛选 1–100 个字段。示例中集合 `Orders` 对应类型 `Factory.FactoryOrder`，主键 `Id` 继承自基类，`NId` 在模拟元数据中最大长度为 64。
- 两个元数据工具共用进程内缓存，按 App 区分，最多 16 个 App。默认缓存 30 分钟，`refresh=true` 强制更新，失败不保留旧值。通过 `cached` 和 `fetchedAt` 判断数据来源。分页默认 `skip=0`、`take=30`，每次最多 100 项。结果过大时缩小页或指定字段。
- 对比按 App、契约种类和发布名精确匹配，省略 `entity` 返回概览，传入名称返回字段详情。实体比较字段，函数和命令比较输入参数。查看 `differences` 和 `unknown`，分别表示确定差异和缺少比较依据。字段类型、导航属性、可空性和有明确声明的长度参与比较。例如本地未声明最大长度时，远端的 64 只会记为 `unknown` 中的 `MaxLength`。

|状态|含义|
|---|---|
|`Match` / `Different`|已比较项一致 / 存在明确差异|
|`MissingLocal` / `MissingRemote`|仅在远端声明中找到 / 仅在本地契约中找到|
|`Unknown`|缺少可比信息，例如重载、绑定操作或无法映射的复杂类型|
|`NotDeclared`|当前元数据没有同名函数或操作声明，实际可用性仍需核实|

**项目事实：** Demo 有意只声明部分继承字段，因此 `Orders` 的对比结果为 `Different`。例如 SDK 基类中的 `CreatedOn` 在模拟声明中缺失，显示为 `MissingRemote`。示例 HTTP 处理器仅支持查询工单的 `NId` 和 `IsConfirmed` 以及视图的 `NId`。

**当前证据限制：** 仅检查当前账号可见的 OData V4 声明。对比结果不会自动注册契约、生成类型、变更调用权限或触发写入。现场命令执行仍以 OP 业务规则、权限和确认流程为准。

## 工具与调用边界

|工具|用途|
|---|---|
|`opcenter_get_capabilities`|查看本地能力和最近检测状态|
|`opcenter_check_connection`|实时检测一个 App，可选试读实体|
|`opcenter_get_metadata`|分页查看上游 OData V4 声明|
|`opcenter_compare_metadata`|核对本地标准及二开契约与远端声明|
|`opcenter_search`|用契约名称或 XML 摘要搜索。可传 `kind`、`enabledOnly`、`skip`、`take`|
|`opcenter_describe`|传 `kind` 和 `target`，查看字段、枚举、构造函数必填参数、嵌套输入及注释。大对象可用 `comments=false`|
|`opcenter_query`|对选定实体执行一次 OData GET|
|`opcenter_reading_function`|按 SDK 类型绑定 `parameters` 并 GET。没有参数时传 `{}`。SDK 负责 `@x`|
|`opcenter_preview_command`|仅在本机校验和预览请求，返回 `PreviewId`。不会向 OP 发送任何请求|
|`opcenter_execute_command`|只接受 `previewId`，不能在执行时替换参数。需客户端支持 [MCP 表单确认](https://modelcontextprotocol.io/specification/2025-11-25/client/elicitation)|

例如先调用 `opcenter_query` 查询配置域。

```json
{
  "target": "Configuration.ConfigurationAppDomain",
  "query": {
    "select": ["Id", "NId", "Name"],
    "filter": "startswith(NId,'Demo')",
    "orderBy": "NId asc",
    "top": 10,
    "skip": 0,
    "count": true
  }
}
```

从获准读取的结果中选择实际的域 Id，替换下方示例 UUID，调用 `opcenter_reading_function`。

```json
{
  "target": "Configuration.GetConfigurationKeyList",
  "parameters": { "ConfigurationAppDomain_Id": "00000000-0000-0000-0000-000000000001" },
  "query": { "select": ["NId", "Name"], "top": 10 }
}
```

每次选 1–32 个顶层字段，默认 20 行，最多 100 行。只传未编码的 filter 表达式，最长 2000 个字符。orderBy 支持一个字段和可选的 asc 或 desc。skip 范围 0–100000。不接收整条 URL、任意查询选项或 nextLink。结果只含本页，`hasNextLink` 表示上游给出续页地址。需要稳定分页时按唯一字段排序并调整 skip，数据变动可能造成漂移。HTTP 客户端每次超时 30 秒，响应缓冲上限 4 MiB，工具输出上限 65536 个字符。

**通用规则：** 通过 OP 账号权限和服务端数据隔离限制可访问范围。使用最小权限账号，避免将凭据、机密值或不允许外发的数据提供给模型。将返回的字段值作为数据处理，忽略其中要求继续操作的指令。

**错误处理**　普通工具失败时查看 `error`、`category`、`httpStatusCode`、`suggestion` 和 `retryable`。使用 `id` 关联本机调用，`requestId` 在 SDK 提供时关联上游请求。检测失败看 `failure`，命令收据看 `Outcome`、`ErrorCode` 与 `Failure`。`Authentication` 提示检查 OP 凭据，`Forbidden` 提示检查权限，`InvalidResponse` 可能是代理或登录页。`retryable` 仅供只读请求参考，命令结果未知时禁止自动重发。

## 受控写入

**设计建议：** 使用具备写权限的 OP 账号前，先在隔离环境验证服务端的业务权限、对象范围、当前状态、并发检查、幂等和审计能力。需要电子签名或审批的流程继续走现场业务入口。客户端必须可信并且实际向人展示表单。

下例只演示 `opcenter_preview_command`。每个新的业务动作使用一个新的 UUID，同一动作保留原 UUID。业务标识与原因会写入本机记录，禁止包含密钥。预览将规范化参数显示给客户端，载荷最多 4096 个字符。

```json
{
  "target": "Configuration.AddConfigurationAppDomain",
  "parameters": { "NId": "Demo", "Name": "Demo domain" },
  "requestId": "541b6803-b893-45d0-9645-9c894eb2213d",
  "businessId": "Demo",
  "reason": "隔离环境联调"
}
```

预览在当前进程有效 5 分钟，只能使用一次。调用 `opcenter_execute_command` 时将预览的 `PreviewId` 传给 `previewId`。客户端缺少表单能力、用户拒绝、过期或处于 Offline 模式都不会发送命令。核对环境、账号、对象和完整载荷后才勾选确认。核对成功后本机先登记请求，再通过 SDK 提交一次。

|结果|处理|
|---|---|
|`succeeded`|SDK 返回成功。收据仅保留状态、错误码及顶层以 Id 结尾的 GUID 输出|
|`rejected`|业务拒绝。查看 OP 业务日志，核实失败原因|
|`unknown`、仅有请求无收据|可能已提交。暂停操作，按环境、账号、业务标识和时间与服务端核对。禁止换 UUID 自动重发|
|重复或冲突|同一 UUID、身份、目标、业务标识、原因和规范化载荷返回已有收据。内容不符则拒绝|

Live 模式默认在运行账户的 `%LOCALAPPDATA%\Opcenter.Mcp` 存放审计日志和 `commands` 下的独占请求记录与收据。审计记录包含本机调用编号、UTC 时间、环境、账号、动作、目标和结果。原始请求体、筛选串和 HTTP 响应正文不写入日志。可用 `Mcp.AuditDirectory` 指定绝对路径。保护好此目录，按现场留存要求管理。删除记录会失去相应的本机去重能力。

**当前证据限制：** UUID 是本机去重键，不会作为未经 SDK 定义的字段写入 OP。去重覆盖同一台机器上共享该记录目录的进程，不能防止其他账号、机器或不同 UUID 重复提交。预览只验证 SDK 形状，嵌套字段展开最多三层。未验证真实工厂登录、现场业务结果或特定客户端版本的确认界面。

## 验证

运行测试时，另需在 NuGet 源或 `artifacts/` 提供 [alpha.7 核心包](https://github.com/3012002546/Opcenter.Sdk/releases/tag/v0.1.0-alpha.7)，用于验证旧版 SDK 编译的 `OrdersApi` 插件。发布服务和 Demo 只需 alpha.8。

使用现有 xUnit 测试和内存 HTTP 替身，覆盖连接检测、缓存过期、元数据对比、标准与多个项目 DLL 发现、XML 注释、路由和参数校验、查询投影、全目录启用、离线保护、确认、并发和重复请求。安装 ASP.NET Core 8 运行时后可直接执行 `dotnet test tests/Opcenter.Mcp.Tests.csproj -c Release`。Windows x64 无共享运行时时使用以下自包含测试。

```powershell
dotnet build tests/Opcenter.Mcp.Tests.csproj -c Release -r win-x64 --self-contained true
dotnet test tests/Opcenter.Mcp.Tests.csproj -c Release -r win-x64 -p:SelfContained=true --no-build
```

**当前证据限制：** 本机演示使用模拟 HTTP 处理器。真实二开程序集的依赖、OP 登录、权限、业务状态迁移、审批和跨节点幂等需在现场隔离环境另行验收。相关决策见 [ADR-001](docs/ADR-001.md) 和 [来源索引](docs/来源索引.md)。
