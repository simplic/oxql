using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OxQL.AspNetCore.Authorization;
using OxQL.AspNetCore.Controllers;
using OxQL.AspNetCore.Resolve;
using OxQL.AspNetCore.Scope;
using OxQL.Core.Models;

namespace OxQL.AspNetCore;

/// <summary>Registers the query controller and the host contracts.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds the query controller. Needs <c>AddOxQLCore</c>, a backend (<c>AddOxQLMongo</c>) and an
    /// <see cref="IOxQLScopeProvider"/>; without a scope provider the host fails on startup, so a
    /// service cannot run the engine unscoped.
    /// </summary>
    /// <typeparam name="T">Kept for source compatibility with the 1.x registration; the engine no longer depends on the document type.</typeparam>
    [Obsolete("The document type is no longer used. Call AddOxQLAspNetCore(configure) without a type argument; this overload will be removed in the next major version.")]
    public static IServiceCollection AddOxQLAspNetCore<T>(this IServiceCollection services, Action<OxQLEndpointOptions>? configure = null) =>
        services.AddOxQLAspNetCore(configure);

    /// <summary>Adds the query controller.</summary>
    public static IServiceCollection AddOxQLAspNetCore(this IServiceCollection services, Action<OxQLEndpointOptions>? configure = null)
    {
        // The environment is read here, once, and travels as data from then on: what a host or
        // a test sets on the options wins over what the machine happens to define.
        var continuousIntegration = RemoteReferenceCheck.ReadContinuousIntegration(
            Environment.GetEnvironmentVariable("CI"),
            Environment.GetEnvironmentVariable("TF_BUILD"));

        var options = new OxQLEndpointOptions { ContinuousIntegration = continuousIntegration };
        configure?.Invoke(options);

        services.Configure<OxQLEndpointOptions>(opts =>
        {
            opts.ContinuousIntegration = continuousIntegration;
            configure?.Invoke(opts);
        });
        services.AddHttpContextAccessor();
        services.AddScoped<IOxQLQueryService, OxQLQueryService>();
        // LEGACY(compat.v1): the legacy pipeline's route; remove with src/OxQL.AspNetCore/Legacy.
        services.TryAddScoped<Legacy.LegacyRoute>();
        services.TryAddSingleton(provider => new Health.RemoteHealthProbe(
            provider.GetRequiredService<OxQLOptions>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<Health.RemoteHealthProbe>>(),
            provider.GetService<TimeProvider>())
        {
            // What the probe measures of an owner is what the keyed fetch goes by, and the other way round.
            Availability = provider.GetService<Core.Engine.OwnerAvailability>(),
        });
        // What the routes say of themselves to an API description beyond their signatures: the body models of the wire, the headers.
        services.TryAddEnumerable(ServiceDescriptor.Transient<Microsoft.AspNetCore.Mvc.ApiExplorer.IApiDescriptionProvider, OpenApi.OxQLApiDescriptionProvider>());
        services.AddHostedService<RemoteReferenceValidationStarter>();
        services.AddTransient<IStartupFilter, ScopeProviderStartupFilter>();
        services.AddTransient<IStartupFilter, DynamicNamespaceStartupFilter>();
        services.AddTransient<IStartupFilter, RemoteReferenceStartupFilter>();

        services.AddOptions<Microsoft.AspNetCore.Mvc.JsonOptions>()
            .Configure<IEnumerable<JsonConverter>>((opts, converters) =>
            {
                foreach (var converter in converters)
                    opts.JsonSerializerOptions.Converters.Add(converter);
            });
        services.AddOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>()
            .Configure<IEnumerable<JsonConverter>>((opts, converters) =>
            {
                foreach (var converter in converters)
                    opts.SerializerOptions.Converters.Add(converter);

                opts.SerializerOptions.MaxDepth = OxQLJson.MaxDepth;
            });

        var mvcBuilder = services.AddControllers()
            .AddApplicationPart(typeof(OxQLController).Assembly)
            .AddJsonOptions(opts =>
            {
                opts.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                opts.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;

                // MVC stops at depth 32: explain's emitted stages of a flatten unwind or a join chain,
                // and a deeply nested stored row, nest deeper and would fail the 200 while it is written.
                opts.JsonSerializerOptions.MaxDepth = OxQLJson.MaxDepth;
            });

        if (options.RequireAuthorization)
            mvcBuilder.AddMvcOptions(mvcOptions => mvcOptions.Conventions.Add(new OxQLAuthorizationConvention(options)));

        return services;
    }

    /// <summary>Registers the scope provider: the one place the engine learns the caller's organisation.</summary>
    public static IServiceCollection AddOxQLScope<TProvider>(this IServiceCollection services)
        where TProvider : class, IOxQLScopeProvider
    {
        services.TryAddScoped<IOxQLScopeProvider, TProvider>();
        return services;
    }

    /// <summary>Registers a scope provider from a delegate.</summary>
    public static IServiceCollection AddOxQLScope(this IServiceCollection services, Func<HttpContext?, Guid?> organisation)
    {
        ArgumentNullException.ThrowIfNull(organisation);

        services.TryAddScoped<IOxQLScopeProvider>(_ => new DelegateOxQLScopeProvider(organisation));
        return services;
    }

    /// <summary>
    /// Registers the host's dynamic entities: entities it defines at runtime, per organisation, which a
    /// contract 2 request queries like the ones the host declares in code. <typeparamref name="TSource"/>
    /// is resolved per request; <paramref name="namespace"/> is the first segment of every dynamic
    /// entity's id, the host's OxQL namespace: the one its own entities are under, where it has any.
    /// A host whose own entities are all under another namespace does not start. The bounds are the
    /// <c>OxQL:Dynamic</c> options.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="namespace"/> is not the first segment of an entity id.</exception>
    public static IServiceCollection AddOxQLDynamicEntities<TSource>(this IServiceCollection services, string @namespace)
        where TSource : class, Model.Dynamic.IDynamicEntitySource
    {
        services.TryAddScoped<Model.Dynamic.IDynamicEntitySource, TSource>();

        return services.AddDynamicEntityModels(@namespace);
    }

    /// <summary>
    /// Registers the host's dynamic entities with a source the host builds itself, once per request
    /// (see <see cref="AddOxQLDynamicEntities{TSource}(IServiceCollection, string)"/>).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="namespace"/> is not the first segment of an entity id.</exception>
    public static IServiceCollection AddOxQLDynamicEntities(this IServiceCollection services, string @namespace, Func<IServiceProvider, Model.Dynamic.IDynamicEntitySource> source)
    {
        ArgumentNullException.ThrowIfNull(source);

        services.TryAddScoped(source);

        return services.AddDynamicEntityModels(@namespace);
    }

    private static IServiceCollection AddDynamicEntityModels(this IServiceCollection services, string @namespace)
    {
        if (!Model.Dynamic.DynamicEntityComposer.IsNamespace(@namespace))
            throw new ArgumentException(
                $"'{@namespace}' cannot be the namespace of dynamic entities: the first segment of an entity id is a lower-case letter followed by lower-case letters, digits and '_'.",
                nameof(@namespace));

        services.TryAddSingleton(provider => new Dynamic.DynamicEntityModels(
            provider.GetRequiredService<Core.Engine.IEntityModelProvider>(),
            provider.GetRequiredService<OxQLOptions>(),
            @namespace,
            provider.GetService<Microsoft.Extensions.Logging.ILogger<Dynamic.DynamicEntityModels>>()));

        return services;
    }

    /// <summary>
    /// Refuses to start when the host's dynamic entities are registered under a namespace none of its
    /// own entities is under. A host whose model is not built when it starts is told by
    /// <see cref="Dynamic.DynamicEntityModels"/> itself, before the first set is composed.
    /// </summary>
    private sealed class DynamicNamespaceStartupFilter(IServiceProvider provider) : IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next)
        {
            if (provider.GetService<Dynamic.DynamicEntityModels>() is not { } dynamic)
                return next;

            try
            {
                _ = provider.GetRequiredService<Core.Engine.IEntityModelProvider>().Model;
            }
            catch (InvalidOperationException)
            {
                // The model is not built yet: the check runs before the first set is composed.
                return next;
            }

            dynamic.Verify();

            return next;
        }
    }

    /// <summary>Refuses to start when no scope provider is registered.</summary>
    private sealed class ScopeProviderStartupFilter(IServiceProvider provider) : IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next)
        {
            using var scope = provider.CreateScope();

            if (scope.ServiceProvider.GetService<IOxQLScopeProvider>() is null)
                throw new InvalidOperationException(
                    "OxQL refuses to start without an IOxQLScopeProvider: register one with AddOxQLScope so every query is scoped to the caller's organisation.");

            return next;
        }
    }
}
