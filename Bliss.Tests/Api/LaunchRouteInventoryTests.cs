using System.Text.Json;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Bliss.Tests.Api;

public sealed class LaunchRouteInventoryTests
{
    [Fact]
    public async Task Inventory_uses_registered_actions_and_keeps_unknown_routes_closed()
    {
        await using var factory = new OidcSecurityApiFactory();
        var actions = factory.Services.GetRequiredService<IActionDescriptorCollectionProvider>()
            .ActionDescriptors.Items.OfType<ControllerActionDescriptor>().ToArray();
        Assert.NotEmpty(actions);
        var rows = actions.SelectMany(action =>
        {
            var methods = action.ActionConstraints?.OfType<Microsoft.AspNetCore.Mvc.ActionConstraints.HttpMethodActionConstraint>()
                .SelectMany(c => c.HttpMethods).Distinct().ToArray() ?? [];
            Assert.NotEmpty(methods);
            var path = "/" + action.AttributeRouteInfo!.Template!.TrimStart('/');
            var constructor = action.ControllerTypeInfo.DeclaredConstructors.FirstOrDefault(c => c.IsPublic);
            return methods.Select(method => new
            {
                method, path, controller = action.ControllerName, action = action.ActionName,
                declaredAuthorization = action.EndpointMetadata.OfType<IAllowAnonymous>().Any() ? "anonymous"
                    : action.EndpointMetadata.OfType<IAuthorizeData>().Any() ? "authorize-plus-controller-checks" : "no-declared-authorization",
                dependencies = constructor?.GetParameters().Select(p => p.ParameterType.FullName).ToArray() ?? [],
                advertiserGate = PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path)),
                creatorStaffGate = PublicAdvertiserRegistrationGate.IsAllowed(method, new PathString(path),
                    creatorRegistrationEnabled: true, staffCreativeReadinessEnabled: true, staffCreativePreparationEnabled: true)
            });
        }).OrderBy(r => r.path).ThenBy(r => r.method).ToArray();
        Assert.Contains(rows, r => r.path == "/api/advertisers/my-campaign-drafts" && r.method == "GET" && r.advertiserGate);
        Assert.Contains(rows, r => r.path == "/api/public/advertising-real-estate/catalog" && r.declaredAuthorization == "anonymous");
        Assert.Contains(rows, r => r.path == "/api/internal/creative-readiness" && !r.advertiserGate && r.creatorStaffGate);
        foreach (var path in new[] { "/api/demonstrations/library", "/api/operations/fuel", "/operations/generated/example.png" })
            Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET", new PathString(path), true, true, true));
        var output = Environment.GetEnvironmentVariable("BLISS_LAUNCH_ROUTE_INVENTORY");
        if (!string.IsNullOrWhiteSpace(output))
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { actionCount = actions.Length, rows },
                new JsonSerializerOptions { WriteIndented = true }));
    }
}
