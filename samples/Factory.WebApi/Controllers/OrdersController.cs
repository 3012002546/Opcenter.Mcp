using Factory.WebApi.Model.Opcenter;
using Microsoft.AspNetCore.Mvc;
using Opcenter.Sdk;

namespace Factory.WebApi.Controllers;

/// <summary>演示业务 Web API 如何复用本项目内定义的 OP 类型。仅操作本进程的模拟工单。</summary>
[ApiController]
[Route("api/orders")]
public sealed class OrdersController : ControllerBase
{
    /// <summary>按编号升序读取模拟工单。</summary>
    [HttpGet]
    public async Task<IActionResult> GetOrders(CancellationToken ct)
    {
        var page = await OpcenterSdk.QueryAsync<FactoryOrder>("Factory", "Orders",
            "$select=NId,IsConfirmed&$orderby=NId%20asc&$skip=0&$top=10", ct);
        if (!page.Succeeded) return StatusCode(StatusCodes.Status502BadGateway);
        return Ok(page.Value.Select(order => new { order.NId, order.IsConfirmed }));
    }

    /// <summary>使用项目 Reading Function 按前缀查询。</summary>
    [HttpGet("find")]
    public async Task<IActionResult> Find([FromQuery] string prefix, CancellationToken ct)
    {
        var page = await FindOrders.QueryAsync(new FindOrders.Request(prefix),
            "$select=NId&$orderby=NId%20asc&$skip=0&$top=10", ct);
        if (!page.Succeeded) return StatusCode(StatusCodes.Status502BadGateway);
        return Ok(page.Value.Select(order => new { order.NId }));
    }

    /// <summary>只确认本地模拟工单。MCP 的受控命令入口独立于本示例。</summary>
    [HttpPost("confirm")]
    public async Task<IActionResult> Confirm([FromBody] ConfirmOrder.Request request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Order?.NId)) return BadRequest();
        var result = await OpcenterSdk.InvokeAsync(ConfirmOrder.Endpoint, request, ct);
        if (result.Succeeded) return Ok(new { request.Order.NId, IsConfirmed = true });
        return result.Error?.ErrorCode switch
        {
            404 => NotFound(),
            409 => Conflict(),
            _ => StatusCode(StatusCodes.Status502BadGateway)
        };
    }
}
