using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Asp.Versioning;
using Asp.Versioning.ApiExplorer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using Newtonsoft.Json;
using Sentry;
using Shoko.Abstractions.Core;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Web.SignalR;
using Shoko.Server.API.ActionConstraints;
using Shoko.Server.API.ActionFilters;
using Shoko.Server.API.Annotations;
using Shoko.Server.API.Authentication;
using Shoko.Server.API.ModelBinders;
using Shoko.Server.API.Resolvers;
using Shoko.Server.API.SignalR;
using Shoko.Server.API.SignalR.Aggregate;
using Shoko.Server.API.Swagger;
using Shoko.Server.API.v3.Helpers;
using Shoko.Server.Plugin;
using Shoko.Server.Server;
using Shoko.Server.Services;
using Shoko.Server.Services.ErrorHandling;
using Shoko.Server.Settings;
using Swashbuckle.AspNetCore.SwaggerGen;
using Swashbuckle.AspNetCore.SwaggerUI;

using File = System.IO.File;

#pragma warning disable CS0618
namespace Shoko.Server.API;

public static partial class APIExtensions
{
    public static IServiceCollection AddAPI(this IServiceCollection services, IPluginManager pluginManager)
    {
        services.AddSingleton<LoggingEmitter>();
        services.AddSingleton<StartupEmitter>();
        services.AddSingleton<IEventEmitter, AiringEventEmitter>();
        services.AddSingleton<IEventEmitter, AnidbEventEmitter>();
        services.AddSingleton<IEventEmitter, AvdumpEventEmitter>();
        services.AddSingleton<IEventEmitter, ConfigurationEventEmitter>();
        services.AddSingleton<IEventEmitter, FileEventEmitter>();
        services.AddSingleton<IEventEmitter, ManagedFolderEventEmitter>();
        services.AddSingleton<IEventEmitter, MetadataEventEmitter>();
        services.AddSingleton<IEventEmitter, NetworkEventEmitter>();
        services.AddSingleton<IEventEmitter, QueueEventEmitter>();
        services.AddSingleton<IEventEmitter, ReleaseEventEmitter>();
        services.AddSingleton<IEventEmitter, RestartEventEmitter>();
        services.AddSingleton<IEventEmitter, SuspensionEventEmitter>();
        services.AddSingleton<IEventEmitter, UserDataEventEmitter>();
        services.AddSingleton<IEventEmitter, UserEventEmitter>();
        services.AddSingleton<IEventEmitter, GroupEventEmitter>();
        services.AddSingleton<IEventEmitter, PluginEventEmitter>();
        services.AddSingleton<IEventEmitter, FilterEventEmitter>();
        services.AddSingleton<RelocationPreviewManager>();
        services.AddSingleton<IEventEmitter, RelocationEventEmitter>();
        services.AddSingleton<IEventEmitter, ActionEventEmitter>();
        services.AddSingleton<EventEmitterRegistry>();
        services.AddScoped<GeneratedPlaylistService>();
        services.AddScoped<FilterFactory>();
        services.AddSingleton<MetadataModelBuilder>();
        services.AddSingleton<MetadataSourceActions>();
        services.AddScoped<WebUIFactory>();

        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = CustomAuthOptions.DefaultScheme;
            options.DefaultChallengeScheme = CustomAuthOptions.DefaultScheme;
        }).AddScheme<CustomAuthOptions, CustomAuthHandler>(CustomAuthOptions.DefaultScheme, _ => { });

        services.AddAuthorization(auth =>
        {
            auth.AddPolicy("admin",
                policy => policy.Requirements.Add(new UserHandler(user => user.IsAdmin == 1)));
            auth.AddPolicy("init",
                policy => policy.Requirements.Add(new UserHandler(user =>
                    user.ID == 0 && user.Username == "init")));
            // Anyone until the server has started, and nobody after. While a setup token guards setup or failure mode,
            // only a caller the handler signed in with it.
            auth.AddPolicy("startup",
                policy => policy.RequireAssertion(context =>
                    context.Resource is HttpContext { RequestServices: var services } &&
                    services.GetRequiredService<ISystemService>() is { IsStarted: false } systemService &&
                    (!(systemService.InSetupMode || systemService.StartupFailedException is not null) ||
                        !systemService.HasSetupToken || context.User.Identity?.IsAuthenticated is true)));
        });

        // Before MVC reads its route templates.
        services.Configure<RouteOptions>(options =>
        {
            options.ConstraintMap[MetadataSourceRouteConstraint.Name] = typeof(MetadataSourceRouteConstraint);
            options.ConstraintMap[MetadataEntityTypeRouteConstraint.Name] = typeof(MetadataEntityTypeRouteConstraint);
        });

        // The documents are read on each request, so a concurrent dictionary lets the core's change
        // while the server runs. Set after Swashbuckle copies the documents into its final options.
        services.PostConfigure<SwaggerGeneratorOptions>(options => options.SwaggerDocs = new ConcurrentDictionary<string, OpenApiInfo>(options.SwaggerDocs));
        services.AddSwaggerGen(
            options =>
            {
                // Resolve the services we'll need from the static service provider
                // since the app is running at this point.
                var provider = ISystemService.StaticServices.GetRequiredService<IApiVersionDescriptionProvider>();
                var webSettings = ISettingsProvider.Instance.GetSettings().Web;

                // A swagger document for each version of the APIs served, kept in step when they change.
                SyncCoreSwaggerDocuments(options.SwaggerGeneratorOptions.SwaggerDocs, ServedApis.Instance.Running);

                // Add a swagger document for each plugin's API versions that it has controllers
                // for, and one for the endpoints it may map itself.
                foreach (var document in GetPluginDocuments(pluginManager, provider))
                    options.SwaggerDoc(document.Name, document.Info);

                // Use document inclusion predicate to separate server and plugin controllers. The documents are those
                // of the final options, read once generating, as these options are copied into them.
                var generatorOptions = new Lazy<SwaggerGeneratorOptions>(() => ISystemService.StaticServices.GetRequiredService<IOptions<SwaggerGeneratorOptions>>().Value);
                options.DocInclusionPredicate(new PluginDocumentInclusionPredicate(pluginManager, name => generatorOptions.Value.SwaggerDocs.ContainsKey(name)).Include);

                options.AddSecurityDefinition(AuthorizeOperationFilter.ApiKeyHeaderScheme,
                    new OpenApiSecurityScheme()
                    {
                        Description = "Shoko API Key Header",
                        Name = "apikey",
                        In = ParameterLocation.Header,
                        Type = SecuritySchemeType.ApiKey,
                        Scheme = "apikey"
                    });
                options.AddSecurityDefinition(AuthorizeOperationFilter.ApiKeyQueryScheme,
                    new OpenApiSecurityScheme()
                    {
                        Description = "Shoko API Key Query Parameter. Useful for clients that can't set headers, such as media players.",
                        Name = "apikey",
                        In = ParameterLocation.Query,
                        Type = SecuritySchemeType.ApiKey,
                        Scheme = "apikey"
                    });
                options.OperationFilter<AuthorizeOperationFilter>();
                options.OperationFilter<MetadataRouteParameterFilter>();
                options.RequestBodyFilter<NullableRequestBodyFilter>();

                // integrate xml comments
                //Locate the XML file being generated by ASP.NET...
                var xmlFile = "Shoko.Server.xml";
                var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
                if (File.Exists(xmlPath))
                {
                    options.IncludeXmlComments(xmlPath);
                }

                options.AddPlugins(pluginManager);

                var v3Enums = typeof(APIExtensions).Assembly.GetTypes()
                    .Concat(typeof(TitleLanguage).Assembly.GetTypes())
                    .Where(a => a.IsEnum)
                    .Where(a =>
                        (a.FullName?.StartsWith("Shoko.Server.API.v3.", StringComparison.InvariantCultureIgnoreCase) ?? false) ||
                        (a.FullName?.StartsWith("Shoko.Abstractions.", StringComparison.InvariantCultureIgnoreCase) ?? false) ||
                        (a.FullName?.StartsWith("Shoko.Server.Providers.", StringComparison.InvariantCultureIgnoreCase) ?? false)
                    )
                    .Concat([
                        typeof(DayOfWeek),
                        typeof(DriveType),
                        typeof(CreatorRoleType),
                        typeof(Microsoft.Extensions.Logging.LogLevel),
                    ])
                    .ToList();
                foreach (var type in v3Enums)
                {
                    var descriptorType = typeof(EnumSchemaFilter<>).MakeGenericType(type);
                    options.SchemaFilterDescriptors.Add(new FilterDescriptor
                    {
                        Type = descriptorType,
                        Arguments = []
                    });
                }

                // OpenAPI 3.0 ignores whatever sits beside a $ref, so a model-typed
                // property would lose its nullable flag and its description.
                options.UseAllOfToExtendReferenceSchemas();
                // A member is nullable as its C# declaration says, not by being a reference type.
                options.SupportNonNullableReferenceTypes();
                options.SchemaFilter<MetadataBodyFieldSchemaFilter>();
                options.MapType<MetadataSource>(MetadataSourceSchema.Create);
                options.MapType<MetadataEntityType>(MetadataEntityTypeSchema.Create);
                options.MapType<PartialDateOnly>(PartialDateSchemas.CreatePartialDateOnly);
                options.MapType<FuzzyDateOnly>(PartialDateSchemas.CreateFuzzyDateOnly);
                options.CustomSchemaIds(GetTypeName);
            });
        services.AddSwaggerGenNewtonsoftSupport();
        services.AddSingleton(PluginApiDocuments.Create);

        // Describe the endpoints plugins map themselves, next to the controllers.
        services.AddEndpointsApiExplorer();
        services.TryAddEnumerable(ServiceDescriptor.Transient<IApiDescriptionProvider, RequestDelegateApiDescriptionProvider>());

        services.AddSingleton<ActorHubFilter>();
        services.AddSingleton<ApiTokenHubFilter>();
        services.AddSignalR(options =>
            {
                options.EnableDetailedErrors = true;
                options.ClientTimeoutInterval = TimeSpan.FromSeconds(60); // default timeout is 30 seconds
                // Every hub call runs for the connection's token.
                options.AddFilter<ActorHubFilter>();
                // A connection closes when its token is invalidated.
                options.AddFilter<ApiTokenHubFilter>();
            })
            .AddNewtonsoftJsonProtocol(o => o.PayloadSerializerSettings.ContractResolver = new ApiContractResolver());

        // Calls from any origin by default, so web clients on other hosts work; an admin may narrow it.
        services.AddCors(options => options.AddDefaultPolicy(builder => ConfigureCors(builder, ISettingsProvider.Instance.GetSettings().Web.AllowedOrigins)));

        // this caused issues with auth. https://stackoverflow.com/questions/43574552
        services.AddMvc(options =>
            {
                options.EnableEndpointRouting = false;
                options.AllowEmptyInputInBodyModelBinding = true;
                foreach (var formatter in options.InputFormatters)
                {
                    if (formatter.GetType() == typeof(NewtonsoftJsonInputFormatter))
                    {
                        ((NewtonsoftJsonInputFormatter)formatter).SupportedMediaTypes.Add(
                            MediaTypeHeaderValue.Parse("text/plain"));
                    }
                }

                options.Filters.Add(typeof(DatabaseBlockedFilter));
                options.Filters.Add(typeof(ManualLinkChangeFilter));

                // Any route may reach a provider, so a provider out of reach or not configured is answered the same way everywhere.
                options.Filters.Add(new MetadataProviderUnavailableAttribute());

                // A corrupt database file, or a write refused while the database is read-only because of one.
                options.Filters.Add(new DatabaseReadOnlyAttribute());

                // Before the simple type binder, which would read any valid value through the type converter.
                options.ModelBinderProviders.Insert(0, new MetadataSourceModelBinderProvider());
                options.ModelBinderProviders.Insert(0, new MetadataEntityTypeModelBinderProvider());
                options.ModelBinderProviders.Insert(0, new EnumMemberModelBinderProvider());

                EmitEmptyEnumerableInsteadOfNullAttribute.MvcOptions = options;
            })
            .AddNewtonsoftJson(json =>
            {
                json.SerializerSettings.MaxDepth = 10;
                json.SerializerSettings.ContractResolver = new ApiContractResolver();
                json.SerializerSettings.NullValueHandling = NullValueHandling.Include;
                json.SerializerSettings.DefaultValueHandling = DefaultValueHandling.Populate;
                // json.SerializerSettings.DateFormatString = "yyyy-MM-dd";
            })
            .ConfigureApplicationPartManager(manager =>
            {
                // Remove the default ControllerFeatureProvider and replace with our custom one
                // that respects API version kill-switch settings.
                var defaultProvider = manager.FeatureProviders
                    .OfType<ControllerFeatureProvider>()
                    .FirstOrDefault();
                if (defaultProvider is not null)
                    manager.FeatureProviders.Remove(defaultProvider);

                manager.FeatureProviders.Add(new ApiVersionControllerFeatureProvider(ServedApis.Instance));
            })
            .AddPluginControllers(pluginManager)
            .AddControllersAsServices();

        // Rebuilds the routes when the APIs served change, so turning one on or off needs no restart.
        services.AddSingleton(provider => new ServedApisChangeProvider(ServedApis.Instance, provider));
        services.AddSingleton<IActionDescriptorChangeProvider>(provider => provider.GetRequiredService<ServedApisChangeProvider>());

        services
            .AddApiVersioning(options =>
            {
                var webSettings = ISettingsProvider.Instance.GetSettings().Web;

                options.ReportApiVersions = true;
                options.AssumeDefaultVersionWhenUnspecified = true;
                options.DefaultApiVersion = new ApiVersion(1, 0);
                options.ApiVersionReader = new ShokoApiReader(webSettings.EnableAPIv2);
            })
            .AddMvc()
            .AddApiExplorer(options =>
            {
                options.GroupNameFormat = "'v'VVV";
                options.SubstituteApiVersionInUrl = true;
            });
        services.AddResponseCaching();

        services.Configure<KestrelServerOptions>(options =>
        {
            options.AllowSynchronousIO = true;
        });
        return services;
    }

    public static IMvcBuilder AddPluginControllers(this IMvcBuilder mvc, IPluginManager pluginManager)
    {
        foreach (var pluginInfo in pluginManager.GetPluginInfos().Where(p => p.IsEnabled && p.CanLoad))
        {
            var assembly = pluginInfo.PluginType!.Assembly;
            if (assembly == typeof(APIExtensions).Assembly)
                continue; //Skip the current assembly, this is implicitly added by ASP.

            mvc.AddApplicationPart(assembly);
        }

        return mvc;
    }

    public static SwaggerGenOptions AddPlugins(this SwaggerGenOptions options, IPluginManager pluginManager)
    {
        foreach (var pluginInfo in pluginManager.GetPluginInfos().Where(p => p.IsEnabled && p.CanLoad))
        {
            var assembly = pluginInfo.PluginType!.Assembly;
            if (assembly == typeof(APIExtensions).Assembly)
                continue; //Skip the current assembly, as these are added earlier.

            var location = assembly.Location;
            var xml = Path.ChangeExtension(location, "xml");
            if (File.Exists(xml))
            {
                options.IncludeXmlComments(xml, true); //Include the XML comments if it exists.
            }
        }

        return options;
    }

    /// <summary>
    /// Names a type's schema. A generic type is its name, <c>Of</c>, its
    /// arguments joined by <c>And</c>, and <c>End</c> where an argument
    /// closes before another follows: <c>ListResultOfEpisode</c>,
    /// <c>DictionaryOfStringAndListResultOfEpisode</c>,
    /// <c>PairOfListOfEpisodeEndAndString</c>. Read word by word, <c>And</c>
    /// and <c>End</c> belong to the innermost open generic, and the end of
    /// the name closes every one still open.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The schema's name.</returns>
    internal static string GetTypeName(Type type)
        => GetTypeName(type, false);

    private static string GetTypeName(Type type, bool closed)
    {
        if (!type.IsGenericType || type.IsGenericTypeDefinition)
            return ConvertTypeName(GenericArityRegex().Replace((type.FullName ?? type.Name).Replace('+', '.'), string.Empty));

        var definition = type.GetGenericTypeDefinition();
        var name = GenericArityRegex().Replace((definition.FullName ?? definition.Name).Replace('+', '.'), string.Empty);
        var arguments = type.GetGenericArguments();
        var parts = arguments.Select((argument, index) => GetTypeName(argument, closed || index < arguments.Length - 1));
        return ConvertTypeName(name) + "Of" + string.Join("And", parts) + (closed ? "End" : string.Empty);
    }


    private static string ConvertTypeName(string fullName)
    {
        string title;
        if (fullName.StartsWith("System.Collections.Generic."))
            title = fullName.Split('.').Skip(3).Join('.');
        else if (fullName.StartsWith("System.") || fullName.StartsWith("Microsoft."))
            title = fullName.Split('.').Skip(1).Join('.');

        // Plugin schemas
        else if (!fullName.StartsWith("Shoko.Server.") && !fullName.StartsWith("Shoko.Abstractions."))
            title = fullName
                .Replace("Shoko.Plugin.", "API.")
                .Replace("API.API.", "API.")
                .Replace(PluginApiVersionRegex(), e => $"APIv{(e.Groups["version"].Success ? e.Groups["version"].Value : "1")}.");

        // APIv0 (API independent plugin abstraction) schemas
        else if (fullName.StartsWith("Shoko.Abstractions."))
            title = fullName
                .Replace("Shoko.Abstractions.", "APIv0.Abstraction.")
                .Replace("TitleLanguage", "LanguageName")
                .Replace("DataModels.", "")
                .Replace("Enums.", "");

        // APIv0 (API independent settings) schemas
        else if (fullName.StartsWith("Shoko.Server.Settings."))
            title = fullName
                .Replace("Shoko.Server.Settings.", "APIv0.Settings.");

        // APIv0 (API independent) schemas
        else if (fullName is "Shoko.Server.TagFilter.Filter")
            title = "APIv0.Shared.TagFilter";
        else if (fullName.StartsWith("Shoko.Server.Server."))
            title = fullName
                .Replace("Shoko.Server.Server.", "APIv0.Shared.")
                .Replace("Enums.", "");
        else if (fullName.StartsWith("Shoko.Common."))
            title = fullName
                .Replace("Shoko.Common.", "APIv0.Shared.")
                .Replace("Enums.", "");
        else if (fullName.StartsWith("Shoko.Server.Providers."))
            title = fullName
                .Replace("Shoko.Server.Providers.", "APIv0.")
                .Replace("AniDB", "Anidb")
                .Replace("TMDB", "Tmdb")
                .Replace("Anidb.Anidb", "Anidb.")
                .Replace("Tmdb.Tmdb", "Tmdb.");
        else if (fullName.StartsWith("Shoko.Server.API.v0.Controllers."))
            title = fullName
                .Replace("Shoko.Server.API.v0.Controllers.", "APIv0.")
                .Replace("Controller", "");
        else if (fullName.StartsWith("Shoko.Server.API.v0.Models."))
            title = fullName
                .Replace("Shoko.Server.API.v0.Models.", "APIv0.");

        // APIv3 schemas
        else if (fullName.StartsWith("Shoko.Server.API.v3.Controllers."))
            title = fullName
                .Replace("Shoko.Server.API.v3.Controllers.", "APIv3.")
                .Replace("Controller", "");
        else if (fullName.StartsWith("Shoko.Server.API.v3.Models."))
            title = fullName
                .Replace("Shoko.Server.API.v3.Models.", "APIv3.")
                .Replace("Common.", "")
                .Replace("Input.", "")
                .Replace("AniDB", "Anidb")
                .Replace("TMDB", "Tmdb")
                .Replace("Anidb.Anidb", "Anidb.")
                .Replace("Tmdb.Tmdb", "Tmdb.")
                .Replace("Image.Image", "Image");

        // All else exposed in APIv3 (mostly from the settings object), in addition to anything in APIv2.
        else
            title = string.Join(".", fullName.Replace("+", ".").Replace("`1", "").Split(".").TakeLast(2));

        return title;
    }

    /// <summary>
    ///   The core's Swagger documents: the group name, the API version and the
    ///   API serving it, newest first.
    /// </summary>
    private static readonly (string Group, ApiVersion Version, CoreApis Api)[] _coreDocuments =
    [
        ("v3", new ApiVersion(3, 0), CoreApis.V3),
        ("v2.1", new ApiVersion(2, 1), CoreApis.V2),
        ("v2", new ApiVersion(2, 0), CoreApis.V2),
    ];

    /// <summary>
    ///   Adds the core's Swagger documents of the APIs served and removes the
    ///   others.
    /// </summary>
    /// <param name="documents">The Swagger documents.</param>
    /// <param name="served">The APIs served.</param>
    internal static void SyncCoreSwaggerDocuments(IDictionary<string, OpenApiInfo> documents, CoreApis served)
    {
        foreach (var (group, version, api) in _coreDocuments)
        {
            if ((served & api) == api)
                documents[group] = CreateInfoForApiVersion(version, isDeprecated: false, "Shoko Server");
            else
                documents.Remove(group);
        }
    }

    private static OpenApiInfo CreateInfoForApiVersion(ApiVersionDescription description, string title)
        => CreateInfoForApiVersion(description.ApiVersion, description.IsDeprecated, title);

    private static OpenApiInfo CreateInfoForApiVersion(ApiVersion apiVersion, bool isDeprecated, string title)
    {
        var info = new OpenApiInfo
        {
            Title = $"{title} API {apiVersion}",
            Version = apiVersion.ToString(),
            Description = $"{title} API."
        };

        if (isDeprecated)
        {
            info.Description += " This API version has been deprecated.";
        }

        return info;
    }

    /// <summary>
    /// Lists the Swagger documents of the enabled plugins: one per API version the plugin has
    /// controllers for, and one for the unversioned endpoints it may map itself when it
    /// registers into the application pipeline and has no controllers of that version.
    /// </summary>
    /// <param name="pluginManager">The plugin manager.</param>
    /// <param name="provider">The API versions of the application.</param>
    /// <returns>The plugin documents, grouped by plugin, newest version first.</returns>
    private static IEnumerable<PluginSwaggerDocument> GetPluginDocuments(IPluginManager pluginManager, IApiVersionDescriptionProvider provider)
    {
        foreach (var pluginInfo in pluginManager.GetPluginInfos().Where(p => p.IsEnabled && p.CanLoad))
        {
            var assembly = pluginInfo.PluginType!.Assembly;
            if (assembly == typeof(APIExtensions).Assembly)
                continue; //Skip the current assembly, as these are added separately.

            var pluginVersions = GetPluginApiVersions(assembly);

            foreach (var description in provider.ApiVersionDescriptions
                         .Where(d => pluginVersions.Contains(d.GroupName))
                         .OrderByDescending(a => a.ApiVersion))
            {
                yield return new(
                    PluginDocumentNames.GetName(pluginInfo, description.GroupName),
                    $"{pluginInfo.Name} {description.GroupName.ToUpperInvariant()}",
                    CreateInfoForApiVersion(description, pluginInfo.Name),
                    HasControllers: true
                );
            }

            // Mapped endpoints are known only once the pipeline is built, so the document is
            // declared for every plugin that could map them.
            if (pluginInfo.ApplicationRegistrationType is not null && !pluginVersions.Contains(PluginDocumentInclusionPredicate.DefaultVersionGroup))
            {
                var groupName = PluginDocumentInclusionPredicate.DefaultVersionGroup;
                yield return new(
                    PluginDocumentNames.GetName(pluginInfo, groupName),
                    $"{pluginInfo.Name} {groupName.ToUpperInvariant()}",
                    CreateInfoForApiVersion(new ApiVersion(1, 0), isDeprecated: false, pluginInfo.Name),
                    HasControllers: false
                );
            }
        }
    }

    /// <summary>
    /// Lists the documents shown in the Swagger UI, each time the UI is loaded.
    /// </summary>
    /// <param name="pluginDocuments">The plugin documents.</param>
    /// <param name="predicate">Assigns the endpoints to the documents.</param>
    /// <param name="apiExplorer">The described endpoints of the application.</param>
    /// <param name="swaggerPrefix">The path the Swagger documents are served under.</param>
    /// <param name="generatorOptions">The generator's options, holding every document it serves.</param>
    /// <param name="pluginApiDocuments">The documents plugins write themselves.</param>
    /// <returns>
    /// The documents of the core APIs served, then every plugin document with controllers or any mapped endpoint,
    /// then the documents plugins write themselves, then every other document the generator serves, such as one a
    /// plugin added itself, by its title or name.
    /// </returns>
    private static IEnumerable<UrlDescriptor> ListSwaggerDocuments(
        IReadOnlyList<PluginSwaggerDocument> pluginDocuments,
        PluginDocumentInclusionPredicate predicate,
        IApiDescriptionGroupCollectionProvider apiExplorer,
        string swaggerPrefix,
        SwaggerGeneratorOptions generatorOptions,
        PluginApiDocuments pluginApiDocuments
    )
    {
        foreach (var (group, _, api) in _coreDocuments)
        {
            if (ServedApis.Instance.Serves(api))
                yield return new() { Url = $"/{swaggerPrefix}/{group}/swagger.json", Name = $"Server {group.ToUpperInvariant()}" };
        }

        foreach (var document in pluginDocuments)
        {
            if (!document.HasControllers && !apiExplorer.ApiDescriptionGroups.Items.SelectMany(group => group.Items).Any(api => predicate.Include(document.Name, api)))
                continue;

            yield return new() { Url = $"/{swaggerPrefix}/{document.Name}/swagger.json", Name = document.DisplayName };
        }

        foreach (var document in pluginApiDocuments.List())
            yield return new() { Url = $"/{swaggerPrefix}/{document.Name}/swagger.json", Name = document.Label };

        var known = _coreDocuments.Select(document => document.Group).Concat(pluginDocuments.Select(document => document.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, info) in generatorOptions.SwaggerDocs.ToArray())
        {
            if (known.Contains(name))
                continue;

            yield return new() { Url = $"/{swaggerPrefix}/{name}/swagger.json", Name = string.IsNullOrWhiteSpace(info.Title) ? name : info.Title };
        }
    }

    /// <summary>
    ///   Sets up the CORS policy: any origin when no origin is listed or
    ///   <c>*</c> is, else only the origins listed, with any method and header.
    /// </summary>
    /// <param name="builder">The policy builder.</param>
    /// <param name="origins">The origins an admin allowed.</param>
    internal static void ConfigureCors(CorsPolicyBuilder builder, IReadOnlyCollection<string> origins)
    {
        // A browser sends an origin without a trailing slash, and matches it exactly.
        var allowed = origins
            .Where(origin => !string.IsNullOrWhiteSpace(origin))
            .Select(origin => origin.Trim().TrimEnd('/'))
            .ToArray();
        if (allowed.Length is 0 || allowed.Contains("*"))
            builder.AllowAnyOrigin();
        else
            builder.WithOrigins(allowed);

        builder.AllowAnyMethod().AllowAnyHeader();
    }

    /// <summary>
    /// A plugin's Swagger document.
    /// </summary>
    /// <param name="Name">The document name, <c>{plugin prefix}.{version group}</c>.</param>
    /// <param name="DisplayName">The name shown in the Swagger UI.</param>
    /// <param name="Info">The document's info block.</param>
    /// <param name="HasControllers">Whether the plugin has controllers for the document's version.</param>
    private sealed record PluginSwaggerDocument(string Name, string DisplayName, OpenApiInfo Info, bool HasControllers);

    public static IApplicationBuilder UseAPI(this IApplicationBuilder app, IPluginManager pluginManager)
    {
        var settings = ISettingsProvider.Instance.GetSettings();
        var webSettings = settings.Web;

        // First, so everything after it sees the host, scheme and client address a trusted proxy forwarded.
        var trustedProxies = TrustedProxies.Parse(webSettings.TrustedProxies, out var invalidProxies);
        if (invalidProxies.Count > 0)
            app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(TrustedProxies))
                .LogWarning("Ignoring the trusted proxies that are not an IP address or CIDR range: {Proxies}", invalidProxies);
        if (trustedProxies.Count > 0)
            app.UseForwardedHeaders(TrustedProxies.CreateOptions(trustedProxies));

        if (SentryInit.GetReporting(settings.Sentry, PluginManager.GetVersionInformation()) is not null)
        {
            app.Use(async (context, next) =>
            {
                try
                {
                    await next.Invoke(context);
                }
                catch (Exception e)
                {
                    try
                    {
                        SentrySdk.CaptureException(e);
                    }
                    catch
                    {
                        // ignore
                    }
                    throw;
                }
            });
        }

#if DEBUG
        app.UseDeveloperExceptionPage();
#else
        if (webSettings.AlwaysUseDeveloperExceptions)
            app.UseDeveloperExceptionPage();
#endif

        // Bring the active web UI's files in line before they are served.
        var webUIService = app.ApplicationServices.GetRequiredService<WebUIService>();
        webUIService.ApplyStartPolicy();

        if (webSettings.EnableSwaggerUI)
        {
            // The documents plugins write themselves are served as they are, before Swashbuckle's route for the same path.
            var pluginApiDocuments = app.ApplicationServices.GetRequiredService<PluginApiDocuments>();
            app.Use(async (context, next) =>
            {
                if (TryRedirectLegacyPluginDocument(context, pluginManager, webSettings.SwaggerUIPrefix))
                    return;
                if (!await pluginApiDocuments.TryServeAsync(context, webSettings.SwaggerUIPrefix))
                    await next(context);
            });
            app.UseSwagger(c =>
            {
                if (webSettings.SwaggerUIPrefix is not "swagger")
                    c.RouteTemplate = c.RouteTemplate.Replace("/swagger/", $"/{webSettings.SwaggerUIPrefix}/");
                c.PreSerializeFilters.Add((swaggerDoc, _) =>
                {
                    // A document that names its servers, such as one for a listener of a plugin's own, keeps
                    // them and its paths as they are. The core's own documents never name any.
                    if (swaggerDoc.Servers is { Count: > 0 })
                        return;

                    var commonPrefix = LongestCommonPathPrefix(swaggerDoc.Paths.Keys);
                    swaggerDoc.Servers ??= [];
                    if (commonPrefix.Length > 0 && commonPrefix != "/")
                        swaggerDoc.Servers.Add(new() { Url = commonPrefix });
                    else
                        swaggerDoc.Servers.Add(new() { Url = "/" });
                    var paths = new OpenApiPaths();
                    foreach (var path in swaggerDoc.Paths)
                    {
                        if (commonPrefix.Length > 0 && path.Key.StartsWith(commonPrefix))
                        {
                            var stripped = "/" + path.Key[commonPrefix.Length..].TrimStart('/');
                            paths.Add(stripped, path.Value);
                        }
                        else
                        {
                            if (path.Value is OpenApiPathItem pathValue)
                            {
                                pathValue.Servers ??= [];
                                pathValue.Servers.Clear();
                                pathValue.Servers.Add(new() { Url = "/" });
                            }

                            paths.Add(path.Key, path.Value);
                        }
                    }
                    swaggerDoc.Paths = paths;
                });
            });
            app.UseSwaggerUI(
                options =>
                {
                    options.RoutePrefix = webSettings.SwaggerUIPrefix;
                    var provider = app.ApplicationServices.GetRequiredService<IApiVersionDescriptionProvider>();

                    // The list is re-read on every UI load: the server documents follow the APIs served, which
                    // may change while the server runs, and plugins map their endpoints after this runs, so a
                    // document only for mapped endpoints is left out while it has none.
                    var pluginDocuments = GetPluginDocuments(pluginManager, provider).ToList();
                    var generatorOptions = app.ApplicationServices.GetRequiredService<IOptions<SwaggerGeneratorOptions>>().Value;
                    var predicate = new PluginDocumentInclusionPredicate(pluginManager, name => generatorOptions.SwaggerDocs.ContainsKey(name));
                    var apiExplorer = app.ApplicationServices.GetRequiredService<IApiDescriptionGroupCollectionProvider>();
                    options.ConfigObject.Urls = ListSwaggerDocuments(pluginDocuments, predicate, apiExplorer, webSettings.SwaggerUIPrefix, generatorOptions, pluginApiDocuments);

                    options.EnablePersistAuthorization();
                });
        }

        app.UseRouting();

        // After routing, so a route always wins over a file of the web UI, even one served from the root.
        // Always in place, as serving can be turned on, and the web UI switched, while running.
        app.UseMiddleware<WebUIMiddleware>();

        // Between routing and the endpoints, so it adds its headers to every endpoint's answer, and before
        // the not-running check, so a preflight is answered in setup and failure mode too.
        app.UseCors();

        app.UseMiddleware<ServerNotRunningMiddleware>();

        // Important for first run at least
        app.UseAuthentication();
        // Everything the request does runs for its token, until the request ends.
        app.UseMiddleware<ActorContextMiddleware>();
        app.UseAuthorization();

        app.UseEndpoints(conf =>
        {
            conf.MapControllers();
            conf.MapHub<LoggingHub>("/signalr/logging");
            conf.MapHub<AggregateHub>("/signalr/aggregate");
            conf.MapHub<StartupHub>("/signalr/startup");
        });

        var registeredPlugins = false;
        foreach (var pluginInfo in pluginManager.GetPluginInfos().Where(p => p is { IsActive: true, HasFailed: false, ApplicationRegistrationType: not null }))
        {
            try
            {
                pluginInfo.ApplicationRegistrationType!
                    .GetMethod(nameof(IPluginApplicationRegistration.RegisterServices), BindingFlags.Public | BindingFlags.Static, [typeof(IApplicationBuilder), typeof(IApplicationPaths)])!
                    .Invoke(null, [app, ApplicationPaths.Instance]);
            }
            // Recorded, not thrown: throwing here would keep the web host from starting at all.
            catch (Exception ex) when (pluginManager is PluginManager manager)
            {
                manager.MarkFailed(pluginInfo, "registering its middleware", ex);
            }

            registeredPlugins = true;
        }

        // Plugin endpoints join an existing data source that never signals a change, and the API
        // explorer cached its endpoints earlier; a new empty source makes it re-read them all.
        if (registeredPlugins)
            app.UseEndpoints(endpoints => endpoints.DataSources.Add(new DefaultEndpointDataSource()));

        app.UseMvc();

        return app;
    }

    /// <summary>
    /// Redirects a request for a plugin's versioned document under its old name, <c>{DllName}-v{version}</c>, to its
    /// name now, <c>{plugin prefix}.v{version}</c>, keeping the file asked for (<c>swagger.json</c>, <c>swagger.yaml</c> or
    /// <c>swagger.yml</c>) and the query.
    /// </summary>
    /// <remarks>
    /// Kept for links made before the rename. Remove at the next major version.
    /// </remarks>
    /// <param name="context">The request.</param>
    /// <param name="pluginManager">The plugin manager.</param>
    /// <param name="swaggerPrefix">The path the Swagger documents are served under.</param>
    /// <returns><c>true</c> when the request was redirected.</returns>
    private static bool TryRedirectLegacyPluginDocument(HttpContext context, IPluginManager pluginManager, string swaggerPrefix)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            return false;
        if (!context.Request.Path.StartsWithSegments($"/{swaggerPrefix}", StringComparison.OrdinalIgnoreCase, out var matched, out var rest) ||
            rest.Value is not { } path || LegacyDocumentFileRegex().Match(path) is not { Success: true } match)
            return false;

        var documentName = match.Groups["name"].Value;
        if (!PluginDocumentNames.TryGetLegacyName(
                pluginManager.GetPluginInfos().Where(p => p is { IsEnabled: true, CanLoad: true } && p.PluginType?.Assembly != typeof(APIExtensions).Assembly),
                documentName,
                out var newName
            ))
            return false;

        context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
        context.Response.Headers.Location = $"{context.Request.PathBase}{matched}/{newName}/{match.Groups["file"].Value}{context.Request.QueryString}";
        return true;
    }

    private static string LongestCommonPathPrefix(IEnumerable<string> paths)
    {
        var arr = paths.ToArray();
        if (arr.Length == 0)
            return string.Empty;

        // Build a map of every segment-bounded prefix → how many paths share it.
        var prefixCounts = new Dictionary<string, int>();
        foreach (var path in arr)
        {
            var pos = 1; // skip leading '/'
            while (pos < path.Length)
            {
                var slash = path.IndexOf('/', pos);
                if (slash < 0)
                    break;
                var prefix = path[..(slash + 1)];
                prefixCounts.TryGetValue(prefix, out var count);
                prefixCounts[prefix] = count + 1;
                pos = slash + 1;
            }
        }

        // Pick the longest prefix that covers ≥90% of paths.
        var threshold = (int)(arr.Length * 0.9);
        var best = string.Empty;
        foreach (var (prefix, count) in prefixCounts)
        {
            if (count >= threshold && prefix.Length > best.Length)
                best = prefix;
        }

        // If no majority prefix, fall back to strict LCP of all paths.
        if (best.Length == 0)
        {
            best = arr[0];
            for (var i = 1; i < arr.Length; i++)
            {
                while (!arr[i].StartsWith(best, StringComparison.Ordinal))
                    best = best[..^1];
                if (best.Length == 0)
                    return string.Empty;
            }

            var lastSlash = best.LastIndexOf('/');
            return lastSlash > 0 ? best[..(lastSlash + 1)] : string.Empty;
        }

        return best;
    }

    private static HashSet<string> GetPluginApiVersions(Assembly assembly)
    {
        var versions = new HashSet<string>();
        var controllerTypes = assembly.GetExportedTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract);

        foreach (var type in controllerTypes)
        {
            var attr = type.GetCustomAttribute<ApiVersionAttribute>();
            if (attr is not null)
            {
                foreach (var v in attr.Versions)
                {
                    versions.Add($"v{v}");
                }
            }
            else
            {
                // No attribute → defaults to v1
                versions.Add("v1");
            }
        }

        return versions;
    }

    [GeneratedRegex(@"(?:[^ ]+\.)?v(?<version>\d+(?:\.\d+)?)?\.(?:Models?\.|DTOs?\.)|(?:[^ ]+\.)?API\.(?:Controllers?\.)?(?:v(?<version>\d+(?:\.\d+)?)\.(?:Models?\.|DTOs?\.)?)?", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.ECMAScript)]
    private static partial Regex PluginApiVersionRegex();

    [GeneratedRegex(@"^/(?<name>[^/]+)/(?<file>swagger\.(?:json|ya?ml))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegacyDocumentFileRegex();

    [GeneratedRegex(@"`\d+")]
    private static partial Regex GenericArityRegex();
}
