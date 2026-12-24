// Copyright (C) 2015-2026 The Neo Project.
//
// RestWebServer.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Versioning;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;
using Neo.Cryptography.ECC;
using Neo.Network.P2P.Payloads.Conditions;
using Neo.Plugins.RestServer.Binder;
using Neo.Plugins.RestServer.Middleware;
using Neo.Plugins.RestServer.Models.Error;
using Neo.Plugins.RestServer.Providers;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using RestServer.Authentication;
using System.Net.Mime;
using System.Net.Security;
using System.Numerics;
using System.Threading.RateLimiting;

namespace Neo.Plugins.RestServer;

internal class RestWebServer
{
    #region Globals

    private readonly RestServerSettings _settings;
    private IHost? _host;

    #endregion

    public static bool IsRunning { get; private set; }

    public RestWebServer()
    {
        _settings = RestServerSettings.Current;
    }

    internal static void AddHostFiltering(IServiceCollection services, string[] allowedHosts)
    {
        services.AddHostFiltering(options =>
        {
            options.AllowedHosts = allowedHosts;
            options.AllowEmptyHosts = false;
        });
    }

    public void Start()
    {
        if (IsRunning)
            return;

        IsRunning = true;

        _host = new HostBuilder().ConfigureWebHost(builder =>
        {
            builder.UseKestrel(options =>
            {
                // Web server configuration
                options.AddServerHeader = false;
                options.Limits.MaxConcurrentConnections = _settings.MaxConcurrentConnections;
                options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(_settings.KeepAliveTimeout);
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
                options.Listen(_settings.BindAddress, unchecked((int)_settings.Port),
                    listenOptions =>
                    {
                        if (string.IsNullOrEmpty(_settings.SslCertFile))
                            return;
                        listenOptions.UseHttps(_settings.SslCertFile, _settings.SslCertPassword, httpsOptions =>
                        {
                            if (_settings.TrustedAuthorities.Length > 0)
                            {
                                httpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                                httpsOptions.ClientCertificateValidation = (cert, chain, err) =>
                                {
                                    if (chain is null || err != SslPolicyErrors.None)
                                        return false;
                                    var authority = chain.ChainElements[^1].Certificate;
                                    return _settings.TrustedAuthorities.Any(a => a.Equals(authority.Thumbprint, StringComparison.OrdinalIgnoreCase));
                                };
                            }
                        });
                    });
            }).ConfigureServices(services =>
            {
                AddHostFiltering(services, _settings.AllowedHosts);

                #region Add Basic auth

                if (_settings.EnableBasicAuthentication)
                    services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, BasicAuthenticationHandler>("Basic", null);

                #endregion

                #region CORS

                // Server configuration
                if (_settings.EnableCors)
                {
                    if (_settings.AllowOrigins.Length == 0)
                        services.AddCors(options =>
                        {
                            options.AddPolicy("All", policy =>
                            {
                                policy.AllowAnyOrigin()
                                .AllowAnyHeader()
                                .WithMethods("GET", "POST");
                                // The CORS specification states that setting origins to "*" (all origins)
                                // is invalid if the Access-Control-Allow-Credentials header is present.
                                //.AllowCredentials() 
                            });
                        });
                    else
                        services.AddCors(options =>
                        {
                            options.AddPolicy("All", policy =>
                            {
                                policy.WithOrigins(_settings.AllowOrigins)
                                .AllowAnyHeader()
                                .AllowCredentials()
                                .WithMethods("GET", "POST");
                            });
                        });
                }

                #endregion

                #region Rate Limiting

                AddRateLimiter(services, _settings);

                #endregion

                services.AddRouting(options => options.LowercaseUrls = options.LowercaseQueryStrings = true);

                #region Compression Configuration

                if (_settings.EnableCompression)
                    services.AddResponseCompression(options =>
                    {
                        options.EnableForHttps = false;
                        options.Providers.Add<GzipCompressionProvider>();
                        options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Append(MediaTypeNames.Application.Json);
                    });

                #endregion

                #region Controllers

                var controllers = services
                    .AddControllers(options =>
                    {
                        options.EnableEndpointRouting = false;

                        if (_settings.EnableBasicAuthentication)
                        {
                            var policy = new AuthorizationPolicyBuilder()
                                            .RequireAuthenticatedUser()
                                            .Build();
                            options.Filters.Add(new AuthorizeFilter(policy));
                        }
                        options.ModelBinderProviders.Insert(0, new NeoBinderProvider());
                    })
                    .ConfigureApiBehaviorOptions(options =>
                    {
                        options.InvalidModelStateResponseFactory = context =>
                            new BadRequestObjectResult(
                                new ParameterFormatExceptionModel(string.Join(' ', context.ModelState.Values.SelectMany(s => s.Errors).Select(s => s.ErrorMessage))))
                            {
                                ContentTypes =
                                    {
                                        MediaTypeNames.Application.Json,
                                    }
                            };
                    })
                    .ConfigureApplicationPartManager(manager =>
                    {
                        var controllerFeatureProvider = manager.FeatureProviders.Single(p => p.GetType() == typeof(ControllerFeatureProvider));
                        var index = manager.FeatureProviders.IndexOf(controllerFeatureProvider);
                        manager.FeatureProviders[index] = new BlackListControllerFeatureProvider();

                        foreach (var plugin in Plugin.Plugins)
                            manager.ApplicationParts.Add(new AssemblyPart(plugin.GetType().Assembly));
                    })
                    .AddNewtonsoftJson(options =>
                    {
                        options.AllowInputFormatterExceptionMessages = true;
                        options.SerializerSettings.ContractResolver = new CamelCasePropertyNamesContractResolver();
                        options.SerializerSettings.Formatting = Formatting.None;

                        foreach (var converter in _settings.JsonSerializerSettings.Converters)
                            options.SerializerSettings.Converters.Add(converter);
                    });

                #endregion

                #region API Versioning

                services.AddVersionedApiExplorer(setupAction =>
                {
                    setupAction.GroupNameFormat = "'v'VV";
                });

                services.AddApiVersioning(options =>
                {
                    options.AssumeDefaultVersionWhenUnspecified = true;
                    options.DefaultApiVersion = new ApiVersion(1, 0);
                    options.ReportApiVersions = true;
                });

                #endregion

                #region Swagger Configuration

                if (_settings.EnableSwagger)
                {
                    var apiVersionDescriptionProvider = services.BuildServiceProvider().GetRequiredService<IApiVersionDescriptionProvider>();
                    services.AddSwaggerGen(options =>
                    {
                        foreach (var description in apiVersionDescriptionProvider.ApiVersionDescriptions)
                        {
                            options.SwaggerDoc(description.GroupName, new OpenApiInfo()
                            {
                                Title = "RestServer Plugin API",
                                Description = "RESTful Web Sevices for neo-cli.",
                                Version = description.ApiVersion.ToString(),
                                Contact = new OpenApiContact()
                                {
                                    Name = "The Neo Project",
                                    Url = new Uri("https://github.com/neo-project/neo"),
                                    Email = "dev@neo.org",
                                },
                                License = new OpenApiLicense()
                                {
                                    Name = "MIT",
                                    Url = new Uri("http://www.opensource.org/licenses/mit-license.php"),
                                },
                            });
                        }

                        #region Enable Basic Auth for Swagger

                        if (_settings.EnableBasicAuthentication)
                        {
                            options.AddSecurityDefinition("basicAuth", new OpenApiSecurityScheme()
                            {
                                Type = SecuritySchemeType.Http,
                                Scheme = "basic",
                                Description = "Input your username and password to access this API.",
                            });
                            options.AddSecurityRequirement(document => new OpenApiSecurityRequirement()
                            {
                                [new OpenApiSecuritySchemeReference("basicAuth", document)] = []
                            });
                        }

                        #endregion

                        options.DocInclusionPredicate((docmentName, apiDescription) =>
                        {
                            var actionApiVersionModel = apiDescription.ActionDescriptor.GetApiVersionModel(ApiVersionMapping.Explicit | ApiVersionMapping.Implicit);
                            if (actionApiVersionModel == null)
                                return true;
                            if (actionApiVersionModel.DeclaredApiVersions.Any())
                                return actionApiVersionModel.DeclaredApiVersions.Any(a => $"v{a}" == docmentName);
                            return actionApiVersionModel.ImplementedApiVersions.Any(a => $"v{a}" == docmentName);
                        });

                        options.UseOneOfForPolymorphism();
                        options.SelectSubTypesUsing(baseType =>
                        {
                            if (baseType == typeof(WitnessCondition))
                            {
                                return new[]
                                {
                                    typeof(BooleanCondition),
                                    typeof(NotCondition),
                                    typeof(AndCondition),
                                    typeof(OrCondition),
                                    typeof(ScriptHashCondition),
                                    typeof(GroupCondition),
                                    typeof(CalledByEntryCondition),
                                    typeof(CalledByContractCondition),
                                    typeof(CalledByGroupCondition),
                                };
                            }

                            return Enumerable.Empty<Type>();
                        });
                        options.MapType<UInt256>(() => new OpenApiSchema()
                        {
                            Type = JsonSchemaType.String,
                            Format = "hash256",
                        });
                        options.MapType<UInt160>(() => new OpenApiSchema()
                        {
                            Type = JsonSchemaType.String,
                            Format = "hash160",
                        });
                        options.MapType<ECPoint>(() => new OpenApiSchema()
                        {
                            Type = JsonSchemaType.String,
                            Format = "hexstring",
                        });
                        options.MapType<BigInteger>(() => new OpenApiSchema()
                        {
                            Type = JsonSchemaType.Integer,
                            Format = "bigint",
                        });
                        options.MapType<byte[]>(() => new OpenApiSchema()
                        {
                            Type = JsonSchemaType.String,
                            Format = "base64",
                        });
                        options.MapType<ReadOnlyMemory<byte>>(() => new OpenApiSchema()
                        {
                            Type = JsonSchemaType.String,
                            Format = "base64",
                        });
                        foreach (var plugin in Plugin.Plugins)
                        {
                            var assemblyName = plugin.GetType().Assembly.GetName().Name ?? nameof(RestServer);
                            var xmlPathAndFilename = Path.Combine(AppContext.BaseDirectory, "Plugins", assemblyName, $"{assemblyName}.xml");
                            if (File.Exists(xmlPathAndFilename))
                                options.IncludeXmlComments(xmlPathAndFilename);
                        }
                    });
                    services.AddSwaggerGenNewtonsoftSupport();
                }

                #endregion

                #region Compression

                if (_settings.EnableCompression)
                    services.Configure<GzipCompressionProviderOptions>(options => options.Level = _settings.CompressionLevel);

                #endregion
            }).Configure(app =>
            {
                app.UseHostFiltering();

                app.UseExceptionHandler(appError =>
                {
                    appError.Run(async context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        context.Response.ContentType = "application/json";

                        var error = context.Features.Get<IExceptionHandlerFeature>();
                        if (error != null)
                        {
                            try
                            {
                                var errorModel = new ErrorModel
                                {
                                    Message = error.Error.GetBaseException().Message,
                                    Name = error.Error.GetType().Name
                                };
                                context.Response.ContentType = "application/json";
                                await context.Response.WriteAsync(
                                    JsonConvert.SerializeObject(errorModel, _settings.JsonSerializerSettings),
                                    context.RequestAborted);
                            }
                            catch (Exception e)
                            {
                                var errorModel = new ErrorModel
                                {
                                    Message = e.Message,
                                    Name = "InternalServerError"
                                };
                                context.Response.ContentType = "application/json";
                                await context.Response.WriteAsync(
                                    JsonConvert.SerializeObject(errorModel, _settings.JsonSerializerSettings),
                                    context.RequestAborted);
                            }
                        }
                        else
                        {
                            context.Response.StatusCode = StatusCodes.Status502BadGateway;
                            context.Response.ContentType = "text/plain";
                            await context.Response.WriteAsync("An error occurred processing your request.");
                        }
                    });
                });

                UseRequestPipeline(app, _settings);

                app.UseMiddleware<RestServerMiddleware>();

                if (_settings.EnableCors)
                    app.UseCors("All");

                if (_settings.EnableCompression)
                    app.UseResponseCompression();

                app.UseExceptionHandler(config =>
                    config.Run(async context =>
                    {
                        var exception = context.Features
                            .GetRequiredFeature<IExceptionHandlerPathFeature>()
                            .Error;
                        var response = new ErrorModel()
                        {
                            Code = exception.HResult,
                            Name = exception.GetType().Name,
                            Message = exception.InnerException?.Message ?? exception.Message,
                        };
                        RestServerMiddleware.SetServerInformationHeader(context.Response);
                        context.Response.StatusCode = 400;
                        await context.Response.WriteAsJsonAsync(response);
                    }));

                if (_settings.EnableSwagger)
                {
                    app.UseSwagger(options =>
                    {
                        options.RouteTemplate = "docs/{documentName}/swagger.json";
                        options.PreSerializeFilters.Add((document, request) =>
                        {
                            if (document is null) return;
                            if (request is null) return;
                            document.Servers ??= new List<OpenApiServer>();
                            document.Servers.Clear();
                            string basePath = $"{request.Scheme}://{request.Host.Value}";
                            document.Servers.Add(new OpenApiServer { Url = basePath });
                        });
                    });
                    app.UseSwaggerUI(options =>
                    {
                        options.RoutePrefix = "docs";
                        foreach (var description in app.ApplicationServices.GetRequiredService<IApiVersionDescriptionProvider>().ApiVersionDescriptions)
                            options.SwaggerEndpoint($"{description.GroupName}/swagger.json", description.GroupName.ToUpperInvariant());
                    });
                }

                app.UseMvc();
            });
        }).Build();
        _host.Start();
    }

    internal static void AddRateLimiter(IServiceCollection services, RestServerSettings settings)
    {
        if (settings.EnableRateLimiting)
        {
            services.AddRateLimiter(options =>
            {
                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: GetRateLimitPartitionKey(httpContext),
                        factory: partition => new FixedWindowRateLimiterOptions
                        {
                            AutoReplenishment = true,
                            PermitLimit = settings.RateLimitPermitLimit,
                            QueueLimit = settings.RateLimitQueueLimit,
                            Window = TimeSpan.FromSeconds(settings.RateLimitWindowSeconds),
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                        }));

                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

                options.OnRejected = async (context, token) =>
                {
                    context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    context.HttpContext.Response.Headers.RetryAfter = settings.RateLimitWindowSeconds.ToString();
                    context.HttpContext.Response.ContentType = "text/plain";

                    if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    {
                        await context.HttpContext.Response.WriteAsync($"Too many requests. Please try again after {retryAfter.TotalSeconds} seconds.", token);
                    }
                    else
                    {
                        await context.HttpContext.Response.WriteAsync("Too many requests. Please try again later.", token);
                    }
                };
            });
        }
    }

    internal static void UseRequestPipeline(IApplicationBuilder app, RestServerSettings settings)
    {
        if (settings.EnableForwardedHeaders)
            app.UseForwardedHeaders(CreateForwardedHeadersOptions(settings));

        // Limit attempts by the trusted client IP before checking credentials.
        if (settings.EnableRateLimiting)
            app.UseRateLimiter();

        if (settings.EnableBasicAuthentication)
            app.UseAuthentication();
    }

    internal static ForwardedHeadersOptions CreateForwardedHeadersOptions(RestServerSettings settings)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        };

        foreach (var proxy in settings.TrustedProxies)
            options.KnownProxies.Add(proxy);

        foreach (var network in settings.TrustedNetworks)
            options.KnownIPNetworks.Add(network);

        return options;
    }

    internal static string GetRateLimitPartitionKey(HttpContext httpContext)
    {
        var remoteAddress = httpContext.Connection.RemoteIpAddress;
        if (remoteAddress?.IsIPv4MappedToIPv6 == true)
            remoteAddress = remoteAddress.MapToIPv4();

        return $"ip:{remoteAddress?.ToString() ?? "unknown"}";
    }
}
