using ApiSupport;
using Opcenter.Sdk;

var app = WebApplication.CreateBuilder(args).Build();
throw new InvalidOperationException("MCP must never launch the business API.");

public sealed class OrdersController : BusinessController { }

// An unrelated service does not need its constructor dependencies resolved.
public sealed class PartsService
{
    public PartsService(Part item) { }
}

[OpcenterApp("Parts")]
public sealed class PartView : Entity<PartView>
{
    public Part? Item { get; set; }
}

[OpcenterApp("Parts")]
public sealed class UpdatePart : AppCommandBase<UpdatePart, UpdatePart.Request, CommandResponse>
{
    public sealed record Request(Detail Detail);
    public sealed record Detail(Part[] Items);
}

[OpcenterApp("Parts")]
public sealed class FindPart : ReadingFunctionBase<FindPart, Part, PartView> { }
