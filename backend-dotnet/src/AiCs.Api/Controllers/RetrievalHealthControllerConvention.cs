using AiCs.Application.Health;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.Controllers;

public sealed class RetrievalHealthControllerConvention(IServiceCollection services)
    : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(IRetrievalHealth)))
        {
            return;
        }

        for (var index = application.Controllers.Count - 1; index >= 0; index--)
        {
            if (application.Controllers[index].ControllerType.AsType() == typeof(HealthController))
            {
                application.Controllers.RemoveAt(index);
            }
        }
    }
}
