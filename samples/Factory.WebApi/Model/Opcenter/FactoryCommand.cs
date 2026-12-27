using Opcenter.Sdk;

namespace Factory.WebApi.Model.Opcenter;

/// <summary>
/// 所有示例命令共用的 App 路由。
/// </summary>
[OpcenterApp("Factory")]
public abstract class FactoryCommand<T, TRequest> : AppCommandBase<T, TRequest, CommandResponse>
    where T : FactoryCommand<T, TRequest>
    where TRequest : class
{
}
