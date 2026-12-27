using Opcenter.Sdk;

namespace Factory.WebApi.Model.Opcenter;

/// <summary>
/// 按编号前缀读取示例工单。
/// </summary>
[OpcenterApp("Factory")]
public sealed class FindOrders : ReadingFunctionBase<FindOrders, FindOrders.Request, OrderView>
{
    /// <summary>
    /// 查询输入。
    /// </summary>
    /// <param name="Prefix">编号前缀。</param>
    public sealed record Request(string Prefix);
}
