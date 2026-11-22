/*
 * This file is part of JunctionRelay.
 *
 * Copyright (C) 2024–present Jonathan Mills, CatapultCase
 *
 * JunctionRelay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * JunctionRelay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with JunctionRelay. If not, see <https://www.gnu.org/licenses/>.
 */

// Regression for audit finding M1: the WebSocket and Docs controllers must go through the
// same auth-mode policy as every other protected controller, and PUT api/docs/sites must
// only accept a folder that really resolves under LAB_DOCS_ROOTS.
// The argument the test command passes is ignored.
using System.Reflection;
using JunctionRelayServer.Controllers;
using JunctionRelayServer.Interfaces;
using JunctionRelayServer.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

// ---------------------------------------------------------------- (a) auth on the controllers
var controllers = new[] { typeof(Controller_WebSocket), typeof(Controller_DashboardWebSocket), typeof(Controller_Docs) };

var actions = controllers
    .SelectMany(c => c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Where(m => m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>().Any())
        .Select(m => (Controller: c, Method: m)))
    .ToList();
Check(actions.Count >= 3, "no actions found on the controllers under test");
Check(controllers.All(c => actions.Any(a => a.Controller == c)), "a controller under test has no HTTP actions");

foreach (var (controller, method) in actions)
{
    Check(!controller.GetCustomAttributes(true).OfType<IAllowAnonymous>().Any(), $"{controller.Name} is marked anonymous");
    Check(!method.GetCustomAttributes(true).OfType<IAllowAnonymous>().Any(), $"{controller.Name}.{method.Name} is marked anonymous");
}

// Run the real global AuthorizeFilter + AuthModeAuthorizationHandler, wired as in Program.cs.
async Task<IActionResult?> Authorize(string mode, Type controller, MethodInfo method)
{
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddAuthentication(o =>
        {
            o.DefaultAuthenticateScheme = "Local";
            o.DefaultChallengeScheme = "Local";
        })
        .AddJwtBearer("Local", _ => { })
        .AddJwtBearer("Clerk", _ => { });
    services.AddAuthorization(o =>
    {
        o.DefaultPolicy = new AuthorizationPolicyBuilder("Local", "Clerk").RequireAuthenticatedUser().Build();
    });
    services.AddSingleton<IAuthModeService>(new FixedAuthMode(mode));
    services.AddScoped<IAuthorizationHandler, AuthModeAuthorizationHandler>();
    using var provider = services.BuildServiceProvider();
    using var scope = provider.CreateScope();

    var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
    http.Request.Path = "/x";
    http.Request.Headers["Upgrade"] = "websocket";
    http.Request.Headers["Connection"] = "Upgrade";

    var metadata = controller.GetCustomAttributes(true).Concat(method.GetCustomAttributes(true)).ToList();
    http.SetEndpoint(new Microsoft.AspNetCore.Http.Endpoint(null, new EndpointMetadataCollection(metadata), method.Name));
    var descriptor = new ActionDescriptor { EndpointMetadata = metadata };
    var actionContext = new ActionContext(http, new RouteData(), descriptor);
    // Same as MVC: the global filter is a factory that picks up the policy provider from DI.
    var filter = (AuthorizeFilter)((IFilterFactory)new AuthorizeFilter()).CreateInstance(scope.ServiceProvider);
    var context = new AuthorizationFilterContext(actionContext, new List<IFilterMetadata> { filter });
    await filter.OnAuthorizationAsync(context);
    return context.Result;
}

foreach (var (controller, method) in actions)
{
    var where = $"{controller.Name}.{method.Name}";
    foreach (var mode in new[] { "local", "cloud" })
    {
        var result = await Authorize(mode, controller, method);
        Check(result is ChallengeResult or ForbidResult or UnauthorizedResult or StatusCodeResult { StatusCode: 401 or 403 },
            $"{where} let an unauthenticated request through in {mode} mode");
    }
    Check(await Authorize("none", controller, method) is null, $"{where} refused a request in open (none) mode");
}

// Sanity: the harness does let an [AllowAnonymous] endpoint through, so the checks above mean something.
var anonymous = typeof(Controller_UnifiedAuth).GetMethods().First(m => m.GetCustomAttributes(true).OfType<IAllowAnonymous>().Any());
Check(await Authorize("local", typeof(Controller_UnifiedAuth), anonymous) is null, "harness refused an [AllowAnonymous] endpoint");

// ---------------------------------------------------------------- (b) docs-site path validator
var tmp = Path.Combine(Path.GetTempPath(), "jr-auth-regression-" + Guid.NewGuid().ToString("N"));
try
{
    var root = Directory.CreateDirectory(Path.Combine(tmp, "docs-root")).FullName;
    var site = Directory.CreateDirectory(Path.Combine(root, "site")).FullName;
    var outside = Directory.CreateDirectory(Path.Combine(tmp, "secret")).FullName;
    var sibling = Directory.CreateDirectory(Path.Combine(tmp, "docs-root-evil")).FullName;
    var roots = new[] { root };

    bool Ok(string? p) => Service_Docs_Sites.TryValidateSitePath(p, roots, out _);

    Check(Ok(site), "folder inside a root was refused");
    Check(Ok(root), "the root itself was refused");
    Check(!Ok(outside), "folder outside the roots was accepted");
    Check(!Ok(sibling), "sibling folder sharing the root's prefix was accepted");
    Check(!Ok("/etc"), "/etc was accepted");
    Check(!Ok(Path.Combine(root, "..", "secret")), "'..' escaping the root was accepted");
    Check(!Ok(Path.Combine(root, "site", "..", "site")), "'..' path was accepted even though it lands inside");
    Check(!Ok("docs-root/site"), "relative path was accepted");
    Check(!Ok(Path.Combine(root, "missing")), "non-existent folder was accepted");
    Check(!Ok(""), "empty path was accepted");
    Check(!Ok(null), "null path was accepted");

    var escape = Path.Combine(root, "escape");
    Directory.CreateSymbolicLink(escape, outside);
    Check(!Ok(escape), "symlink escaping the root was accepted");

    Directory.CreateDirectory(Path.Combine(outside, "nested"));
    Check(!Ok(Path.Combine(escape, "nested")), "path through a symlink escaping the root was accepted");

    var relativeEscape = Path.Combine(site, "rel-escape");
    Directory.CreateSymbolicLink(relativeEscape, Path.Combine("..", "..", "secret"));
    Check(!Ok(relativeEscape), "relative symlink escaping the root was accepted");

    var inside = Path.Combine(root, "alias");
    Directory.CreateSymbolicLink(inside, site);
    Check(Ok(inside), "symlink that stays inside the root was refused");

    // A root reached through a symlink still works for folders that really sit under it.
    var rootLink = Path.Combine(tmp, "root-link");
    Directory.CreateSymbolicLink(rootLink, root);
    Check(Service_Docs_Sites.TryValidateSitePath(site, new[] { rootLink }, out _), "folder under a symlinked root was refused");
    Check(Service_Docs_Sites.TryValidateSitePath(Path.Combine(rootLink, "site"), new[] { root }, out _), "path via a symlinked root was refused");
    Check(!Service_Docs_Sites.TryValidateSitePath(Path.Combine(rootLink, "escape"), new[] { rootLink }, out _), "escape via a symlinked root was accepted");

    // The env-backed overload used by PUT api/docs/sites reads LAB_DOCS_ROOTS.
    Environment.SetEnvironmentVariable(Service_Docs_Sites.RootsVar, root);
    Check(Service_Docs_Sites.TryValidateSitePath(site, out _), "LAB_DOCS_ROOTS overload refused a folder inside");
    Check(!Service_Docs_Sites.TryValidateSitePath(escape, out var why) && why is not null, "LAB_DOCS_ROOTS overload accepted a symlink escape");
}
finally
{
    Environment.SetEnvironmentVariable(Service_Docs_Sites.RootsVar, null);
    try { Directory.Delete(tmp, true); } catch { }
}

Console.WriteLine("PASS: WebSocket and Docs controllers refuse anonymous requests in local/cloud mode and stay open in none mode; docs-site paths must resolve under LAB_DOCS_ROOTS");

sealed class FixedAuthMode : IAuthModeService
{
    private readonly string _mode;
    public FixedAuthMode(string mode) => _mode = mode;
    public Task<string> GetCurrentAuthModeAsync() => Task.FromResult(_mode);
    public Task SetAuthModeAsync(string mode) => Task.CompletedTask;
    public Task<bool> IsAuthConfiguredAsync() => Task.FromResult(_mode != "none");
    public Task<bool> RequiresSetupAsync() => Task.FromResult(false);
}
