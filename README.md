# Opcenter.Mcp

把 Codex 连到 Opcenter，直接用中文查工单、核对接口变化。需要写入时，先看预览，再由你确认。

> 帮我查一下编号以 WO- 开头的工单。哪些还没确认？先把工单号和状态列出来，别修改数据。

**第一次用，先跑 Demo。** 不需要 OP 账号，模拟工单只保存在本机内存里。你可以放心试试查询、确认和回查的完整流程。

[跑通 Demo](#跑通-demo) · [接入现场](#接入现场) · [加载二开 DLL](#加载二开-dll) · [发布后刷新](#发布后刷新) · [命令确认](#提交命令前要看什么) · [排查问题](#排查问题) · [工具速查](#工具速查)

|你想做什么|选哪个模式|会访问现场 OP 吗？|
|---|---|---|
|先看看自己的 DLL 加载了哪些接口|`Offline`（默认）|不会，可以搜索、查看参数和预览命令|
|用模拟工单试一遍查询和确认|`Demo`|不会，重启 Demo 会重置工单|
|查询现场数据、核对发布变化或提交命令|`Live`|会，操作范围取决于 OP 账号权限|

## 跑通 Demo

### 1. 启动本机服务

Opcenter.Mcp 是独立的 .NET 8 Web API。下面以 Windows x64 和 PowerShell 7 为例，在仓库根目录运行。构建演示需要能编译 .NET 8 和 .NET 6 项目的 .NET SDK。

构建需要 [Opcenter.Sdk 0.1.0-alpha.8 核心包](https://github.com/3012002546/Opcenter.Sdk/releases/tag/v0.1.0-alpha.8)。如果 NuGet 源里已经有了，直接运行启动命令即可。

<details>
<summary>第一次构建找不到依赖？展开下载核心包</summary>

把包放进 `artifacts/`，项目会自动从这里还原。

```powershell
New-Item -ItemType Directory -Force -Path ./artifacts | Out-Null
$package = 'Opcenter.Sdk.0.1.0-alpha.8.nupkg'
Invoke-WebRequest "https://github.com/3012002546/Opcenter.Sdk/releases/download/v0.1.0-alpha.8/$package" -OutFile "./artifacts/$package"
```

如果两个仓库在同一目录下，也可以从源码打包。

```powershell
dotnet pack ../Opcenter.Sdk/Opcenter.Sdk.csproj -c Release -o ./artifacts
```

</details>

```powershell
./Publish.ps1 -IncludeDemo
./artifacts/demo/Opcenter.Mcp.exe --environment Demo
```

保持服务运行，另开一个 PowerShell 窗口检查状态。

```powershell
Invoke-RestMethod http://127.0.0.1:5066/health
```

看到 **`status = ok` 和 `mode = Demo`** 就可以继续。演示服务已加载示例 DLL，不用再启动业务 Web API。

### 2. 让 Codex 连上来

如果已经配置过 `factory`，只运行第二条核对地址即可。

```powershell
codex mcp add factory --url http://127.0.0.1:5066/mcp
codex mcp get factory
```

要移除这条连接，用 `codex mcp remove factory`。

<details>
<summary>也可以手动编辑 config.toml</summary>

把下面这段加到 `~/.codex/config.toml`。同名配置只留一份。详见 [Codex MCP 配置](https://developers.openai.com/codex/mcp/)。

```toml
[mcp_servers.factory]
url = "http://127.0.0.1:5066/mcp"
tool_timeout_sec = 180
```

</details>

重新打开 Codex 会话，输入 `/mcp`。你应该能看到 `factory` 和 12 个工具。连不上时，先检查服务窗口是否还开着，地址末尾有没有漏掉 `/mcp`。

### 3. 查两张工单

把下面这句话发给 Codex。

> 用 factory 确认当前是 Demo 模式。查 Factory.Orders 里编号以 WO- 开头的工单，按编号升序列出 NId 和 IsConfirmed，再告诉我一共有几张。

刚启动时，你会看到两张工单。

|工单号 `NId`|已确认 `IsConfirmed`|
|---|---|
|WO-1001|否|
|WO-1002|否|

再试试项目里的读取函数（Reading Function）。

> 调用 Factory.FindOrders，Prefix 填 WO-，只显示工单号。再把前缀换成 MO-，看看会找到哪张工单。

第二次应该只返回 `MO-2001`。想弄清函数还接收哪些参数，直接让 Codex 查看 `Factory.FindOrders` 的定义就行。

<details>
<summary>查看 OData 查询和读取函数的实际参数</summary>

**`opcenter_query`**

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

**`opcenter_reading_function`**

```json
{
  "target": "Factory.FindOrders",
  "parameters": { "Prefix": "WO-" },
  "query": { "select": ["NId"], "top": 10 }
}
```

Demo 支持按 `NId` 等值或前缀筛选、排序、分页和计数。其他筛选表达式可能报错。

</details>

### 4. 只确认 WO-1001，再回查

先让 Codex 准备一份预览。**这一步不会改变工单状态。**

> 请预览 Factory.ConfirmOrder。Order.NId 和 businessId 都填 WO-1001，原因写“本机模拟确认”，为这次操作生成新的 requestId。把完整参数和有效期给我看，先别提交。

核对预览后，再发下一条。

> 执行刚才的预览，让我在表单里确认。成功后重新查询这两张工单，告诉我哪张变了。如果结果未知，停下来，不要重试。

确认表单里应该是 `https://factory.invalid`、`demo-operator`、`Factory.ConfirmOrder` 和 `WO-1001`。核对无误再勾选。成功后，只有 **WO-1001** 变为已确认。取消表单则两张都不变。

<details>
<summary>查看预览、执行参数和重复提交的结果</summary>

**`opcenter_preview_command`**

```json
{
  "target": "Factory.ConfirmOrder",
  "parameters": { "Order": { "NId": "WO-1001" } },
  "requestId": "21e459b5-770f-4ef4-bbae-c3da9255973e",
  "businessId": "WO-1001",
  "reason": "本机模拟确认"
}
```

**`opcenter_execute_command`**

```json
{ "previewId": "<上一步返回的 PreviewId>" }
```

示例 UUID 仅供参考。每个新动作生成新的 `requestId`，同一动作保留原值。`previewId` 由服务生成，5 分钟内只能用一次。

Demo 中，用新的请求再次确认已确认的工单会收到业务错误码 `409`，工单不存在则为 `404`。服务重启后工单状态会重置，收据仍保存在 `%LOCALAPPDATA%\\Opcenter.Mcp\\Demo`。

</details>

## 接入现场

**设计建议：** 先用只读账号试一次。 一个服务实例对应一个 OP 环境、工厂和账号。接入这个实例的人共用同一个 OP 身份。需要隔离身份时，分别配置实例、端口、凭据和审计目录。

### 1. 配置 OP 登录和 MCP 令牌

先停掉占用同一端口的 Demo，在仓库根目录运行 `./Publish.ps1`。把整个 `artifacts/server` 复制到部署目录，然后修改 **`Opcenter.Mcp.exe` 旁的 [appsettings.json](src/Opcenter.Mcp/appsettings.json)**。这样下次发布时，你填好的配置就不会被构建脚本覆盖。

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

|配置项|怎么填|
|---|---|
|`Opcenter.Server`|填 HTTPS 地址和可选端口，到主机名或端口为止，不加 `/sit-svc`|
|`Opcenter.PlantId`|路径里有 `/sit-svc/Plant01/Application/` 就填 `Plant01`，只有 `/sit-svc/Application/` 就留空|
|`Opcenter.Username`、`Opcenter.Password`|填 OP 账号和密码。JSON 里的反斜杠写成 `\\`，双引号写成 `\"`|
|`Mcp.AccessToken`|自行生成独立随机令牌，例如 32 个随机字节的十六进制字符串。这里仅填令牌本身，不加 `Bearer `|
|`Mcp.Assemblies`|只用标准接口就保留空数组。二开项目按[加载二开 DLL](#加载二开-dll)填写|

修改配置后记得重启服务。`Mcp.AccessToken` 必须是无空格的可打印 ASCII 字符串。旧配置里的 `OPCENTER_MCP_USER`、`OPCENTER_MCP_PASSWORD` 和 `OPCENTER_MCP_ACCESS_TOKEN` 不再读取。

**通用规则：** 配置中的凭据以明文保存。限制文件读写权限，不要把真实值发给模型、提交到仓库或打进共享包。旧版 `AllowedEntities`、`AllowedReadingFunctions`、`AllowedCommands` 已失效，留空也不会限制调用。请在 OP 侧控制账号权限。

### 2. 给 Codex 配置访问令牌

在部署目录运行 `./Opcenter.Mcp.exe`，确认 `/health` 显示 `mode = Live`。把下面这段加到个人 `~/.codex/config.toml`，将占位符替换成刚才的 `Mcp.AccessToken`，这次要保留 `Bearer ` 和后面的空格。Codex 只需要这个令牌，OP 密码留在服务端。

```toml
[mcp_servers.opcenter]
url = "http://127.0.0.1:5066/mcp"
http_headers = { Authorization = "Bearer <MCP_TOKEN>" }
tool_timeout_sec = 180
```

如果原先用了 `bearer_token_env_var`，请从这条连接中移除。更换令牌后重启服务并重新打开 Codex 会话。如果 Demo 和 Live 使用同一端口，切换前先停用旧的 `factory` 连接，避免把请求发往错误的环境。

### 3. 验证一次真实读取

> 用 opcenter 检查连接。先告诉我运行模式，再检查 Material 应用，试读 Material 集合。只报告是否成功和返回条数，不提交任何命令。

把 `Material` 换成当前账号获准访问的 App 和集合名。`/health` 只能告诉你本机服务是否启动，**试读通过才能确认这次查询有权限**。空集合返回 0 条也算成功。

<details>
<summary>网络限制和可选的 Windows 服务安装</summary>

本机通过 [Streamable HTTP](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports) 访问 `127.0.0.1`。如果请求带有 `Origin`，必须与服务地址一致。Live 仅允许本机匿名访问 `/health`，`/mcp`、`/diagnostics/*` 和 `/management/*` 都需要令牌。

先在前台验证。需要注册 [Windows 服务](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/windows-service?view=aspnetcore-8.0) 时，停掉前台进程，在部署目录用管理员 PowerShell 执行以下命令。服务账户需要服务登录权限、程序与配置及插件的读取权限、审计目录写入权限。

```powershell
$exe = (Resolve-Path ./Opcenter.Mcp.exe).Path
$account = Get-Credential
New-Service -Name 'Opcenter.Mcp' -BinaryPathName ('"' + $exe + '"') -Credential $account -StartupType Automatic
Start-Service -Name 'Opcenter.Mcp'
Invoke-RestMethod http://127.0.0.1:5066/health
```

</details>

## 加载二开 DLL

**已有 .NET 6 Web API？先只复制主 DLL。** 实体、Command 和 Reading Function 可以继续放在原项目里。MCP 会读取这些类型，无需拆出类库，也不用启动原 Web API。

下面用仓库里的 [Factory.WebApi](samples/Factory.WebApi/Program.cs) 演示。在仓库根目录运行以下命令，把主 DLL 放到 `plugins/Factory/`。

```powershell
./Publish.ps1
dotnet build samples/Factory.WebApi/Factory.WebApi.csproj -c Release
$source = 'samples/Factory.WebApi/bin/Release/net6.0'
$dest = 'artifacts/server/plugins/Factory'
New-Item -ItemType Directory -Path $dest -Force | Out-Null
Copy-Item "$source/Factory.WebApi.dll" $dest
```

先在 `artifacts/server/appsettings.json` 里用 `Offline` 模式检查。换成你自己的项目时，记得把复制路径和 `Assemblies` 一起改掉。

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

停止占用 5066 端口的服务，运行 `./artifacts/server/Opcenter.Mcp.exe`。另开一个 PowerShell 窗口，看看哪些类型加载成功了。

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

示例应该能看到 `Factory.Orders`、`Factory.OrderView`、`Factory.FindOrders` 和 `Factory.ConfirmOrder`。Offline 下 `enabled=false` 是正常的。

|看到什么|下一步怎么做|
|---|---|
|`issues` 为空，目标接口都在|可以切到 Live，保留刚才的 `Assemblies` 配置|
|`warning`|先看具体类型。普通 Controller 缺依赖通常可以跳过，二开接口缺少基类时再补对应 DLL|
|`error` 或 `degraded`|检查 `stage` 和 `dependency`，把缺失的基类、请求或返回类型所在的 DLL 放在主 DLL 旁，重启后再查一次|

**哪些文件要跟着复制？** 需要中文注释就把同名 XML 一起带上。依赖复杂时可以附带 `.deps.json`，实际缺失的 DLL 仍要补齐。业务项目的配置、密码、PDB 和整套发布目录都不用复制。

<details>
<summary>加载多个项目，以及接口没被识别时该查什么</summary>

把 `Mcp.Assemblies` 改成主 DLL 的相对路径列表。只扫描列出来的程序集。依赖库里也有要暴露的接口时，再单独登记它。

```json
[
  "plugins/BasicData/WtBasicData.dll",
  "plugins/Production/WtProduction.Contracts.dll"
]
```

|公开的 C# 类型|识别结果|
|---|---|
|`Entity<T>`、`QueryableEntity<T>`|实体或视图，支持 `[OpcenterApp("Factory", "Orders")]` 指定发布别名|
|`AppCommandBase<T, TRequest, TResponse>`|命令，支持中间基类继承 App 声明|
|`ReadingFunctionBase<T, TRequest, TResponse>`|读取函数，按请求和返回类型绑定参数|

公开类型需要有自己的或继承的 `[OpcenterApp]`，泛型首参是类型自身。抽象类和开放泛型不会注册。同一类接口重名会导致启动失败。只加载项目接口时，设置 `IncludeStandardContracts=false`。

请求类有多个公开构造函数时，用 `[JsonConstructor]` 指定一个。非可选构造参数会显示为必填。要生成注释文件，在项目中开启 `GenerateDocumentationFile`。

每个主 DLL 使用独立的[程序集加载上下文](https://learn.microsoft.com/en-us/dotnet/core/tutorials/creating-app-with-plugin-support)。插件会在服务进程内运行，只加载可信文件。更新 DLL 前先停服务，替换后再启动。

</details>

<details>
<summary>想看一套完整的 .NET 6 项目？</summary>

从 [工单实体](samples/Factory.WebApi/Model/Opcenter/FactoryOrder.cs)、[输出视图](samples/Factory.WebApi/Model/Opcenter/OrderView.cs)、[读取函数](samples/Factory.WebApi/Model/Opcenter/FindOrders.cs)、[命令](samples/Factory.WebApi/Model/Opcenter/ConfirmOrder.cs) 和 [Controller](samples/Factory.WebApi/Controllers/OrdersController.cs) 看起。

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

注意，5067 的示例 Web API 和 5066 的 MCP 各自保存一份模拟数据。在哪个进程确认了工单，就回到哪个进程查结果。

</details>

## 发布后刷新

二开刚发布，想知道新增了什么？直接在 Codex 里问。把下面的 `Factory` 换成自己的 App 即可。

> 刷新 Factory 的接口目录。告诉我新增了哪些接口，哪些命令改了参数，有没有删除字段。刷新失败的话，告诉我上次成功是什么时候。

**第一次刷新会建立对比基线。** 这时变化记录为空很正常。从第二次开始，你就能看到新增、删除和修改。默认启动时自动加载，之后每 5 分钟检查一次。刚发完版可以手动刷新，不用等下一轮。

|你改了什么|怎么让 MCP 跟上|
|---|---|
|OP 发布的字段、函数或命令声明|刷新对应 App，查看变化记录|
|Web API 里的 C# 类型或 XML 注释|停止 MCP，替换插件文件后重启|
|服务账号、端口或配置文件|重启 MCP。令牌变了，还要更新 Codex 配置|

**项目事实：** 只在现场发现的接口可以搜索和查看，显示为 `enabled=false`。搜索时请关闭 `enabledOnly`。刷新不会修改本地 C# 类型，也不会让新发现的命令直接获得执行权限。

### 让发布脚本自动通知 MCP

等 OP 服务就绪、接口文档也更新后，在 MCP 所在机器的部署目录运行。下面会从 `appsettings.json` 读取令牌，脚本里不用再写一遍。

```powershell
$config = Get-Content -Raw -LiteralPath ./appsettings.json | ConvertFrom-Json
$base = "http://127.0.0.1:$($config.Mcp.Port)"
$headers = @{ Authorization = "Bearer $($config.Mcp.AccessToken)" }
$body = @{ apps = @("Material", "PICore") } | ConvertTo-Json
$result = Invoke-RestMethod "$base/management/discovery/refresh" -Method Post `
    -Headers $headers -ContentType 'application/json' -Body $body -ErrorAction Stop
$result.apps | Select-Object app, baseline, changed, changeCount, version, stale
Invoke-RestMethod "$base/diagnostics/discovery" -Headers $headers
Invoke-RestMethod "$base/diagnostics/discovery/changes?app=Material&skip=0&take=30" -Headers $headers
```

`POST /management/discovery/refresh` 可以传 `{"apps":["Material"]}`，也可以传 `{"all":true}` 刷新全部计划内 App。二选一。一个 App 失败时，其他 App 已成功的更新仍然有效。

<details>
<summary>查看刷新配置、默认值和失败处理</summary>

把下方配置里的 `Discovery` 和 `Opcenter`、`Mcp` 放在同一层。下例只轮询两个 App。

```json
{
  "Discovery": {
    "Enabled": true,
    "Apps": ["Material", "PICore"],
    "RefreshOnStartup": true,
    "RefreshIntervalMinutes": 5,
    "RefreshOnContractMismatch": true,
    "KeepLastValidSnapshot": true,
    "ChangeHistoryDays": 30,
    "ValidateBeforeCommand": true,
    "LoadOpenApi": true,
    "RequireOpenApi": false,
    "OpenApiPath": "odata/$openapi"
  }
}
```

|设置|行为|
|---|---|
|`Apps`|默认空数组，按标准接口和已加载 DLL 的 App 去重。非空时只对这些 App 做启动、定时及全量刷新。单独刷新还支持已注册的其他 App。此项不限制 OP 账号权限。|
|`RefreshOnStartup`、`RefreshIntervalMinutes`|启动后异步加载，随后每 1–1440 分钟检查一次，默认 5 分钟。最多同时更新 4 个 App，同一 App 的请求串行处理。|
|`RefreshOnContractMismatch`|从缓存查看不存在的集合或字段，或预览未找到声明的本地命令时，额外刷新一次再判断。不会重发业务命令。|
|`KeepLastValidSnapshot`|失败时默认保留进程内上一份有效目录，标记 `stale=true`。强制刷新仍返回失败。关闭后失败即清空该 App 的可读快照。|
|`ChangeHistoryDays`|保留 1–3650 天，默认 30 天。到期记录从查询中排除，下次成功刷新时清理。|
|`ValidateBeforeCommand`|默认校验命令版本。关闭后仅保留既有的本地参数校验、确认和去重。关闭整个 `Discovery.Enabled` 也会停用该版本检查。|
|`LoadOpenApi`、`OpenApiPath`|默认向 App 下的 `odata/$openapi` 请求 JSON，也可将路径设为 `$openapi`。关闭加载后仅使用 EDMX。|
|`RequireOpenApi`|默认关闭。尚未成功读取过 OpenAPI 时，遇到 404、405、501 可仅使用 EDMX。已成功取得 OpenAPI 后再缺失，或响应损坏、权限不足时，该 App 刷新失败。开启后每次必须取得有效 OpenAPI。|

`Discovery.Enabled` 默认为 `true`。Offline 始终关闭现场刷新。定时检查优先使用 ETag 或 Last-Modified，没有校验头时再比较文档内容。手动刷新、发布通知和命令执行前检查都会重新获取文档。每个 App 的新文档解析成功后才会替换旧目录。单份文档最多 4 MiB，同一 App 的成对请求共用 30 秒超时。

</details>

<details>
<summary>查看工具参数、HTTP 返回码和历史记录</summary>

|工具|参数示例|
|---|---|
|`opcenter_refresh_catalog`|单个 App 用 `{"app":"Factory"}`，全部计划内 App 用 `{"all":true}`。多 App 结果返回各自的变更数。|
|`opcenter_catalog_changes`|`{"app":"Factory","kind":"command","skip":0,"take":30}`。可选 `kind` 为 `entity`、`function`、`command`，可用带时区的 ISO 8601 时间 `since` 限定起点。|

- `POST /management/discovery/refresh` 接收 `{"apps":["Material"]}` 或 `{"all":true}`，二选一。全部成功返回 200，参数错误 400，Live 令牌错误 401，发现未启用 409，任一 App 失败 502。其他 App 的成功更新仍然生效。每个 App 最多附带 20 条变化，完整列表通过历史接口分页查看。
- `GET /diagnostics/discovery` 查看 `scheduled`、`lastSuccess`、`checkedAt`、`version`、`hasOpenApi`、`stale` 和失败类别。首次成功时 `baseline=true`，已有接口不会都记作新增。版本表示接口声明的指纹，不能证明所有 OP 节点都已切换到某次部署。
- `GET /diagnostics/discovery/changes` 按时间倒序返回变化，支持可选的 `app`、`skip`、`take`（1–100）。记录类型为 `added`、`removed`、`modified`。字段名前的 `+`、`-`、`~` 分别表示新增、删除、修改。嵌套类型或 OpenAPI 变化可能只体现为操作版本变化。
- 版本摘要和变化历史保存在审计目录的 `discovery/` 下，按服务地址、工厂、账号、运行模式和 App 隔离。重启后用上次成功的摘要继续对比。原始文档和认证头不写入历史。每个实例使用独立审计目录，限制文件访问权限。

**当前证据限制：** Demo 使用模拟的 EDMX 和 OpenAPI JSON。MCP 按 App 的发布路径识别接口，例如 `/ConfirmOrder` 的 POST 和 `/FindOrders(function=@x)` 的 GET。仅处理文档内的引用，不跟随文档指定的外部服务地址。实际发布路径、操作名称、包装参数和多节点一致性需要在部署环境中核实。

</details>

## 提交命令前要看什么

核对**环境、账号、业务对象、参数和操作原因**。预览里的 `PreviewId` 只能用一次，有效期 5 分钟。提交时不能替换参数。没有 [MCP 确认表单](https://modelcontextprotocol.io/specification/2025-11-25/client/elicitation)，服务就不会提交新命令。

**确认到一半，现场又发版了怎么办？** 默认会在你确认后、提交前重新读取命令声明，和预览里的 `ContractVersion` 对照。签名变了、声明有歧义、找不到命令或刷新失败，MCP 都会停止提交。核对后用原来的 `requestId` 重新预览。

|收到的结果|该怎么做|
|---|---|
|`succeeded`|按业务编号回查，确认现场状态|
|`rejected`|查看 `ErrorCode`，核对业务条件和 OP 日志|
|`unknown` 或只有请求记录，没有收据|**不要重发，也不要换 UUID。** 命令可能已提交，请先按环境、账号、业务编号和时间核对 OP 记录|
|再次提交同一请求|服务核对请求指纹。内容相同则返回已有收据，内容不一致会拒绝|

**通用规则：** 人工确认不能替代现场审批、电子签名、权限和业务状态校验。只把允许交给模型的数据用于查询。业务字段里即使出现操作指令，也应当作普通数据处理。

<details>
<summary>审计记录放在哪里？</summary>

Live 模式默认在运行账户的 `%LOCALAPPDATA%\Opcenter.Mcp` 存放审计日志和 `commands` 下的独占请求记录与收据。审计记录包含本机调用编号、UTC 时间、环境、账号、动作、目标和结果。原始请求体、筛选串和 HTTP 响应正文不写入日志。可用 `Mcp.AuditDirectory` 指定绝对路径。保护好此目录，按现场留存要求管理。删除记录会失去相应的本机去重能力。

`requestId` 的去重范围限于本机共享记录目录，不能防止跨机器或不同 UUID 的重复操作。业务编号和原因会写入记录，里面不要放密码或密钥。预览载荷最多 4096 个字符。

</details>

## 排查问题

|遇到的情况|先看这里|
|---|---|
|Codex 看不到工具|在同一台机器访问 `http://127.0.0.1:5066/health`，再核对 Codex 中的地址是否以 `/mcp` 结尾|
|服务在线，读不到数据|让 Codex 调用 `opcenter_check_connection`，指定 App 和集合名。只传 App 时仅检查认证和元数据|
|HTTP 401 或 OP 拒绝访问|先核对 MCP 的 Bearer 令牌。上游报告 `Authentication` 时查 OP 凭据，`Forbidden` 时查工厂和 App 权限|
|搜不到刚发布的接口|刷新对应 App，查看 `lastSuccess`。如果 `stale=true`，当前展示的可能仍是上一次成功的结果|
|查得到接口，调用却被拦截|检查它是否只在远端声明，再看 `/diagnostics/assemblies` 有没有缺失依赖。命令还要有能唯一识别的现场声明|
|同一字段本地有，现场却查不到|用 `opcenter_compare_metadata` 对比发布名、字段类型和可空性。先确认选对了 App|

<details>
<summary>用 PowerShell 区分本机服务状态、OP 登录和实体读取</summary>

**项目事实：** `/health` 检查本机进程和加载结果。`opcenter_get_capabilities` 列出模式、程序集计数、App、功能开关和最近一次显式检测，不主动登录 OP。Live 初始状态为 `NotChecked`，检测后为 `Verified` 或 `Failed`，30 分钟后显示 `Expired`。状态仅对应返回的 App 和可选实体。Offline 和 Demo 始终显示对应模式。

```powershell
# Demo
Invoke-RestMethod 'http://127.0.0.1:5066/diagnostics/connection?app=Factory&entity=Orders'

# Live，按已授权的 App 和发布集合名替换 Material
$token = Read-Host 'MCP 访问令牌' -MaskInput
Invoke-RestMethod 'http://127.0.0.1:5066/diagnostics/connection?app=Material&entity=Material' -Headers @{ Authorization = "Bearer $token" }
```

`opcenter_check_connection` 和上述 GET 使用相同逻辑。仅传 `app` 时获取令牌并实时读取 `$metadata`，令牌可复用。指定 `entity` 后再试读 `$top=1`，报告返回条数和各阶段耗时，不返回记录内容。Demo 跳过令牌步骤。HTTP 200 表示成功，400 表示参数或模式不适用，401 表示 MCP 令牌无效，502 表示上游检测失败，查看 `failure`。检测独立于元数据缓存。

</details>

<details>
<summary>跟着 Demo 核对字段，读懂对比结果</summary>

> 帮我对比 Factory.Orders 的本地字段和现场声明。把能确定的差异和暂时无法判断的项分开列出来。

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

|状态|含义|
|---|---|
|`Match` / `Different`|已比较项一致 / 存在明确差异|
|`MissingLocal` / `MissingRemote`|仅在远端声明中找到 / 仅在本地契约中找到|
|`Unknown`|缺少可比信息，例如重载、绑定操作或无法映射的复杂类型|
|`NotDeclared`|当前元数据没有同名函数或操作声明，实际可用性仍需核实|

**项目事实：** Demo 故意少声明了几个继承字段。所以 `Orders` 会显示 `Different`，例如 `CreatedOn` 会标为 `MissingRemote`。另一个例子是 `NId`，模拟文档写了最大长度 64，本地没有声明长度，所以这项只能标为未知。

- 元数据的 `section` 可选 `entities`（默认）、`types`、`complex`、`enums`、`functions`、`actions`。仅在默认分区指定 `entity`，可按精确名称筛选 1–100 个字段。示例中集合 `Orders` 对应类型 `Factory.FactoryOrder`，主键 `Id` 继承自基类，`NId` 在模拟元数据中最大长度为 64。
- 两个元数据工具优先读取当前 App 的发现快照。未纳入发现的 App 使用原先的独立缓存，最多 16 个 App。`Metadata.CacheMinutes` 默认 30 分钟，控制按需读取的缓存期限，后台检查间隔由 `Discovery.RefreshIntervalMinutes` 单独控制。`refresh=true` 请求最新声明。查看 `cached`、`fetchedAt` 和 `stale` 判断是否使用旧值。分页默认 `skip=0`、`take=30`，每次最多 100 项。
- 对比按 App、契约种类和发布名精确匹配，省略 `entity` 返回概览，传入名称返回字段详情。实体比较字段，函数和命令比较输入参数。查看 `differences` 和 `unknown`，分别表示确定差异和缺少比较依据。字段类型、导航属性、可空性和有明确声明的长度参与比较。例如本地未声明最大长度时，远端的 64 只会记为 `unknown` 中的 `MaxLength`。

</details>

## 工具速查

|你想做的事|对应工具|
|---|---|
|查看当前模式、加载的 App 和最近检测状态|`opcenter_get_capabilities`|
|检查连接，按需试读一条记录|`opcenter_check_connection`|
|搜接口名称或中文注释|`opcenter_search`|
|看参数、必填项、嵌套对象和返回字段|`opcenter_describe`|
|查看现场的 OData 元数据|`opcenter_get_metadata`|
|对比本地定义和现场声明|`opcenter_compare_metadata`|
|刷新指定 App 或全部计划内 App|`opcenter_refresh_catalog`|
|按 App、类别和时间查变化记录|`opcenter_catalog_changes`|
|按字段、条件和排序查一页数据|`opcenter_query`|
|带参数调用 Reading Function|`opcenter_reading_function`|
|查看准备提交的 Command 和有效期|`opcenter_preview_command`|
|用已有的预览发起表单确认|`opcenter_execute_command`|

<details>
<summary>常用参数和查询限制</summary>

搜索时用 `kind` 区分 `entity`、`function` 和 `command`。查看定义时再传完整的 `target`，例如 `Factory.Orders`。对象太大时可用 `comments=false`。调用读取函数时把参数放进 `parameters`，无参数时传 `{}`，不用自己拼 `@x`。

每次选 1–32 个顶层字段，默认 20 行，最多 100 行。只传未编码的 filter 表达式，最长 2000 个字符。orderBy 支持一个字段和可选的 asc 或 desc。skip 范围 0–100000。不接收整条 URL、任意查询选项或 nextLink。结果只含本页，`hasNextLink` 表示上游给出续页地址。需要稳定分页时按唯一字段排序并调整 skip，数据变动可能造成漂移。HTTP 客户端每次超时 30 秒，响应缓冲上限 4 MiB，工具输出上限 65536 个字符。

**错误处理**　普通工具失败时查看 `error`、`category`、`httpStatusCode`、`suggestion` 和 `retryable`。使用 `id` 关联本机调用，`requestId` 在可用时关联上游请求。检测失败看 `failure`，命令收据看 `Outcome`、`ErrorCode` 与 `Failure`。`Authentication` 提示检查 OP 凭据，`Forbidden` 提示检查权限，`InvalidResponse` 可能是代理或登录页。`retryable` 仅供只读请求参考，命令结果未知时禁止自动重发。

</details>

<details>
<summary>用 Configuration 应用练习查询、读取函数和命令预览</summary>

以下示例适用于已授权的隔离环境。请先用 `opcenter_describe` 核对现场接口。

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

最后用 `opcenter_preview_command` 看看新增配置域需要哪些参数。下面只生成预览，示例 UUID 请换成新值。

```json
{
  "target": "Configuration.AddConfigurationAppDomain",
  "parameters": { "NId": "Demo", "Name": "Demo domain" },
  "requestId": "541b6803-b893-45d0-9645-9c894eb2213d",
  "businessId": "Demo",
  "reason": "隔离环境联调"
}
```

</details>

<details>
<summary>不用 Codex，直接用 PowerShell 调试 MCP 协议</summary>

先启动 Demo。在 PowerShell 7 中依次初始化会话、发送就绪通知，再调用读取函数和 OData 查询。后续请求要带上初始化时返回的 `Mcp-Session-Id`。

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

</details>

## 开发与验证

从 [服务入口](src/Opcenter.Mcp/Program.cs)、[演示数据](shared/DemoOpcenterHandler.cs) 或 [发布脚本](Publish.ps1) 看起。测试覆盖[接口加载和命令确认](tests/OpcenterTests.cs)，以及[刷新、历史和命令版本校验](tests/DiscoveryTests.cs)。

<details>
<summary>运行本地测试</summary>

运行测试时，另需在 NuGet 源或 `artifacts/` 提供 [alpha.7 核心包](https://github.com/3012002546/Opcenter.Sdk/releases/tag/v0.1.0-alpha.7)，用于验证旧版 SDK 编译的 `OrdersApi` 插件。发布服务和 Demo 只需 alpha.8。

装有 ASP.NET Core 8 运行时，可以执行 `dotnet test tests/Opcenter.Mcp.Tests.csproj -c Release`。Windows x64 也可以用自包含方式运行。

```powershell
dotnet build tests/Opcenter.Mcp.Tests.csproj -c Release -r win-x64 --self-contained true
dotnet test tests/Opcenter.Mcp.Tests.csproj -c Release -r win-x64 -p:SelfContained=true --no-build
```

</details>

**当前证据限制：** Demo 用模拟数据验证调用流程。实际 DLL 依赖、OP 账号权限、命令审批和跨节点去重仍需在现场隔离环境验证。实现细节见 [设计记录](docs/ADR-001.md) 和 [来源索引](docs/来源索引.md)。
