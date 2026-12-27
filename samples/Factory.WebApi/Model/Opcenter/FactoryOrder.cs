using Opcenter.Sdk;

namespace Factory.WebApi.Model.Opcenter;

/// <summary>
/// 示例工单，发布集合名为 Orders。
/// </summary>
[OpcenterApp("Factory", "Orders")]
public sealed class FactoryOrder : Entity<FactoryOrder>
{
    /// <summary>
    /// 示例工单编号。
    /// </summary>
    public string? NId { get; set; }

    /// <summary>
    /// 示例工单是否已确认，仅用于本地演示。
    /// </summary>
    public bool IsConfirmed { get; set; }
}
