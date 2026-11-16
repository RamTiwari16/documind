using DocuMind.Api.Http;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.ArchitectureTests;

/// <summary>ADR-009: the HTTP layer is MVC controllers, and they all share one base so none of them can miss its rules.</summary>
public class ControllerConventionTests
{
    private static readonly Type[] Controllers = typeof(Program).Assembly.GetTypes()
        .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract)
        .ToArray();

    [Fact]
    public void The_api_has_controllers_so_the_rules_are_not_vacuous()
    {
        Controllers.ShouldNotBeEmpty();
    }

    [Fact]
    public void Every_controller_derives_from_ApiControllerBase()
    {
        // ApiControllerBase carries [ApiController]. Without it an error from the controller (a 500 from the exception handler,
        // for one) is written without a ProblemDetails body, so a controller outside the base breaks the error format.
        Controllers.Where(type => !typeof(ApiControllerBase).IsAssignableFrom(type)).Select(type => type.FullName).ShouldBeEmpty();
    }

    [Fact]
    public void Controllers_are_public_and_sealed()
    {
        // MVC only discovers public controllers; sealed because nothing derives from a controller.
        Controllers.Where(type => !type.IsPublic || !type.IsSealed).Select(type => type.FullName).ShouldBeEmpty();
    }
}
