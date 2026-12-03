using System.Diagnostics;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace OpenParrot.Shared.Endpoints;

/// <summary>
/// Extension methods for wiring per-resource endpoint modules into the
/// ASP.NET Core pipeline. Hand-rolled discovery (no Scrutor) so the
/// dependency surface stays minimal.
/// </summary>
public static class EndpointModuleExtensions
{
    private static readonly Assembly SharedAssembly = typeof(IEndpointModule).Assembly;

    /// <summary>
    /// Discovers every concrete <see cref="IEndpointModule"/> in the calling
    /// service's assembly and registers each as a transient service. Test
    /// harnesses that want to inject a sentinel can register additional
    /// <see cref="IEndpointModule"/> services directly on the host's
    /// <see cref="IServiceCollection"/>; the resolver walks whatever the DI
    /// graph hands back, so external assemblies are honored.
    /// </summary>
    /// <remarks>
    /// Walks the stack to find a caller outside <see cref="SharedAssembly"/>,
    /// because the JIT/R2R inliner in .NET 10 collapses the single-frame
    /// <c>Assembly.GetCallingAssembly()</c> lookup into the shared library
    /// itself when this method is called from a top-level statement
    /// <c>Program.cs</c>.
    /// </remarks>
    public static IServiceCollection AddEndpointModules(this IServiceCollection services) =>
        AddEndpointModules(services, ResolveCallerAssembly());

    private static Assembly ResolveCallerAssembly()
    {
        var trace = new StackTrace(fNeedFileInfo: false);
        for (var i = 0; i < trace.FrameCount; i++)
        {
            var frame = trace.GetFrame(i);
            var declaringType = frame?.GetMethod()?.DeclaringType;
            var assembly = declaringType?.Assembly;
            if (assembly is null || assembly == SharedAssembly)
            {
                continue;
            }
            return assembly;
        }

        return Assembly.GetEntryAssembly() ?? SharedAssembly;
    }

    /// <summary>
    /// Registers every concrete <see cref="IEndpointModule"/> in
    /// <paramref name="assembly"/> as a transient service. Use this overload
    /// when the caller's assembly cannot be reliably inferred (e.g. in test
    /// harnesses or dynamic module loading).
    /// </summary>
    public static IServiceCollection AddEndpointModules(this IServiceCollection services, Assembly assembly)
    {
        var moduleTypes = DiscoverModuleTypes(assembly);
        foreach (var type in moduleTypes)
        {
            services.AddTransient(typeof(IEndpointModule), type);
        }
        return services;
    }

    /// <summary>
    /// Resolves every <see cref="IEndpointModule"/> from the request scope's
    /// service provider and invokes <see cref="IEndpointModule.MapEndpoints"/>
    /// in registration order. Must be called on the application pipeline
    /// (after <c>WebApplication.Build</c>), not on a service collection.
    /// </summary>
    public static IApplicationBuilder MapEndpointModules(this IApplicationBuilder app)
    {
        if (app is not IEndpointRouteBuilder routes)
        {
            throw new InvalidOperationException(
                $"{nameof(MapEndpointModules)} must be called on the application pipeline, not on a service collection.");
        }

        var sp = routes.ServiceProvider;
        var modules = sp.GetServices<IEndpointModule>().ToArray();
        foreach (var module in modules)
        {
            module.MapEndpoints(routes);
        }
        return app;
    }

    private static IReadOnlyList<Type> DiscoverModuleTypes(Assembly assembly) =>
        assembly
            .GetTypes()
            .Where(t => typeof(IEndpointModule).IsAssignableFrom(t))
            .Where(t => t is { IsClass: true, IsAbstract: false })
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();
}
