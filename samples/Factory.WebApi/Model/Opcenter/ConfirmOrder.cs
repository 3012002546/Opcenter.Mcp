using Opcenter.Sdk;

namespace Factory.WebApi.Model.Opcenter;

/// <summary>
/// 确认一张模拟工单，Order.NId 为工单编号。执行前必须预览并由用户确认。
/// </summary>
public sealed class ConfirmOrder : FactoryCommand<ConfirmOrder, ConfirmOrder.Request>
{
    /// <summary>
    /// 示例工单引用。
    /// </summary>
    /// <param name="NId">工单编号。</param>
    public sealed record OrderReference(string NId);

    /// <summary>
    /// 命令输入。
    /// </summary>
    /// <param name="Order">需要确认的工单。</param>
    public sealed record Request(OrderReference Order);
}
