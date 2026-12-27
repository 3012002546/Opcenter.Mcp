using Opcenter.Sdk;

namespace Factory.WebApi.Model.Opcenter;

/// <summary>
/// 示例工单视图。
/// </summary>
[OpcenterApp("Factory")]
public sealed class OrderView : QueryableEntity<OrderView>
{
    /// <summary>
    /// 示例工单编号。
    /// </summary>
    public string? NId { get; set; }
}
