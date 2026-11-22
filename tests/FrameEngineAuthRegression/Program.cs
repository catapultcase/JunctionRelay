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

using System.Reflection;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using JunctionRelayServer.Controllers;
using JunctionRelayServer.Interfaces;
using JunctionRelayServer.Models;
using JunctionRelayServer.Services;
using JunctionRelayServer.Utils;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static bool IsAnonymous(MethodInfo method) =>
    method.GetCustomAttributes(true).OfType<IAllowAnonymous>().Any()
    || method.DeclaringType!.GetCustomAttributes(true).OfType<IAllowAnonymous>().Any();

static bool IsGet(MethodInfo method) =>
    method.GetCustomAttributes(true).OfType<HttpMethodAttribute>()
        .Any(attribute => attribute.HttpMethods.Contains("GET"));

static List<MethodInfo> HttpActions(Type controller) =>
    controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Where(method => method.GetCustomAttributes(true).OfType<HttpMethodAttribute>().Any())
        .ToList();

var layouts = typeof(Controller_FrameEngine_Layouts);
var rendering = typeof(Controller_FrameEngine_Rendering);
var media = typeof(Controller_FrameEngine_Media);

MethodInfo Action(Type controller, string name) =>
    controller.GetMethod(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
    ?? throw new Exception($"{controller.Name}.{name} not found");

// The only FrameEngine GET routes that stay anonymous are the read-only asset content routes
// that devices/display clients load directly from URLs embedded in their payloads.
var anonymousDeviceRoutes = new[] { "GetRiveFileContent", "GetBackgroundImageContent", "GetBackgroundVideoContent" };

var protectedActions = new[]
{
    Action(layouts, "GetFrameLayouts"),
    Action(layouts, "GetFrameLayout"),
    Action(rendering, "GetThumbnail"),
};

foreach (var method in protectedActions)
{
    Check(!IsAnonymous(method), $"{method.DeclaringType!.Name}.{method.Name} is still [AllowAnonymous]");
}

foreach (var controller in new[] { layouts, rendering })
{
    foreach (var method in HttpActions(controller))
        Check(!IsAnonymous(method), $"{controller.Name}.{method.Name} is [AllowAnonymous]");
}

var mediaActions = HttpActions(media);
var anonymousMedia = mediaActions.Where(IsAnonymous).Select(method => method.Name).OrderBy(name => name).ToList();
Check(anonymousMedia.SequenceEqual(anonymousDeviceRoutes.OrderBy(name => name)),
    $"unexpected anonymous media actions: {string.Join(", ", anonymousMedia)}");
foreach (var method in mediaActions.Where(IsAnonymous))
    Check(IsGet(method), $"{method.Name} is anonymous but is not read-only GET");

// Run the real global AuthorizeFilter and AuthModeAuthorizationHandler, wired as in Program.cs.
async Task<IActionResult?> Authorize(string mode, Type controller, MethodInfo method)
{
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = "Local";
            options.DefaultChallengeScheme = "Local";
        })
        .AddJwtBearer("Local", _ => { })
        .AddJwtBearer("Clerk", _ => { });
    services.AddAuthorization(options =>
    {
        options.DefaultPolicy = new AuthorizationPolicyBuilder("Local", "Clerk").RequireAuthenticatedUser().Build();
    });
    services.AddSingleton<IAuthModeService>(new FixedAuthMode(mode));
    services.AddScoped<IAuthorizationHandler, AuthModeAuthorizationHandler>();
    using var provider = services.BuildServiceProvider();
    using var scope = provider.CreateScope();

    var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
    http.Request.Path = "/x";

    var metadata = controller.GetCustomAttributes(true).Concat(method.GetCustomAttributes(true)).ToList();
    http.SetEndpoint(new Microsoft.AspNetCore.Http.Endpoint(null, new EndpointMetadataCollection(metadata), method.Name));
    var descriptor = new ActionDescriptor { EndpointMetadata = metadata };
    var actionContext = new ActionContext(http, new RouteData(), descriptor);
    var filter = (AuthorizeFilter)((IFilterFactory)new AuthorizeFilter()).CreateInstance(scope.ServiceProvider);
    var context = new AuthorizationFilterContext(actionContext, new List<IFilterMetadata> { filter });
    await filter.OnAuthorizationAsync(context);
    return context.Result;
}

foreach (var method in protectedActions)
{
    var where = $"{method.DeclaringType!.Name}.{method.Name}";
    foreach (var mode in new[] { "local", "cloud" })
    {
        var result = await Authorize(mode, method.DeclaringType!, method);
        Check(result is ChallengeResult or ForbidResult or UnauthorizedResult or StatusCodeResult { StatusCode: 401 or 403 },
            $"{where} let an unauthenticated request through in {mode} mode");
    }
    Check(await Authorize("none", method.DeclaringType!, method) is null,
        $"{where} refused a request in open (none) mode");
}

foreach (var method in mediaActions.Where(IsAnonymous))
{
    Check(await Authorize("local", media, method) is null,
        $"{media.Name}.{method.Name} stopped being an anonymous read-only device asset route");
}

var sourcePath = args.Length > 0
    ? args[0]
    : Path.Combine("JunctionRelay_Server", "Services", "Service_Database_Initializer.cs");
var source = File.ReadAllText(sourcePath);
var schemaStart = source.IndexOf("CREATE TABLE IF NOT EXISTS FrameLayouts (", StringComparison.Ordinal);
Check(schemaStart >= 0, "FrameLayouts schema not found");
var schemaEnd = source.IndexOf(");", schemaStart, StringComparison.Ordinal) + 2;
var schema = source[schemaStart..schemaEnd];

var scratch = Directory.CreateTempSubdirectory("jr-frameengine-auth-").FullName;
try
{
    using var db = new SqliteConnection("Data Source=:memory:");
    db.Open();
    db.Execute(schema);

    var environment = new FakeWebHostEnvironment { ContentRootPath = scratch };
    var dbPath = Path.Combine(scratch, "data", "frameengine.db");
    var dbPathProvider = new DatabasePathProvider(dbPath);
    var manager = new Service_Database_Manager_FrameEngine(db, environment, dbPathProvider);

    var layout = new Model_Frame_Layout
    {
        DisplayName = "Thumbnail regression",
        LayoutType = "PRE_RENDERED_IMAGE",
        Width = 1280,
        Height = 720,
        HasThumbnail = true,
        ThumbnailPath = "frameengine/thumbnails/missing.png",
        ThumbnailGeneratedAt = DateTime.UtcNow,
        CloudTemplateId = "template",
        CloudVariantId = "variant",
    };
    var id = await manager.CreateFrameLayoutAsync(layout);
    var before = await manager.GetFrameLayoutByIdAsync(id);

    var controller = new Controller_FrameEngine_Rendering(
        manager,
        new Service_FrameEngine(environment, new DataDirectoryProvider(scratch)),
        environment,
        dbPathProvider)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    var result = await controller.GetThumbnail(id);
    Check(result is NotFoundObjectResult, "missing thumbnail did not return not found");

    var after = await manager.GetFrameLayoutByIdAsync(id);
    Check(after is not null, "layout disappeared after thumbnail GET");
    Check(after!.HasThumbnail == before!.HasThumbnail
        && after.ThumbnailPath == before.ThumbnailPath
        && after.ThumbnailGeneratedAt == before.ThumbnailGeneratedAt,
        "thumbnail GET changed the database row");
}
finally
{
    SqliteConnection.ClearAllPools();
    try { Directory.Delete(scratch, true); } catch { }
}

Console.WriteLine("PASS: FrameEngine layout reads and thumbnails require auth; device asset routes stay anonymous and read-only; thumbnail GET does not write the database");

sealed class FixedAuthMode : IAuthModeService
{
    private readonly string _mode;
    public FixedAuthMode(string mode) => _mode = mode;
    public Task<string> GetCurrentAuthModeAsync() => Task.FromResult(_mode);
    public Task SetAuthModeAsync(string mode) => Task.CompletedTask;
    public Task<bool> IsAuthConfiguredAsync() => Task.FromResult(_mode != "none");
    public Task<bool> RequiresSetupAsync() => Task.FromResult(false);
}

sealed class FakeWebHostEnvironment : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "FrameEngineAuthRegression";
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = "";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = "";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
