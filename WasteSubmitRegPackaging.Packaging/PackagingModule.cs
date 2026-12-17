using Amazon.S3;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.Packaging.Endpoints;
using WasteSubmitRegPackaging.Packaging.Infrastructure;
using WasteSubmitRegPackaging.SharedKernel.Infrastructure.Modules;

namespace WasteSubmitRegPackaging.Packaging;

/// <summary>The module's only public entry point.</summary>
public static class PackagingModule
{
    public static IServiceCollection AddPackagingModule(this IServiceCollection services)
    {
        services.AddModuleDbContext<PackagingDbContext>();
        services.AddHandlersFromAssembly(typeof(PackagingModule).Assembly);
        services.AddScoped<IPackagingSubmissionRepository, PackagingSubmissionRepository>();
        services.AddOptions<PackagingOptions>().BindConfiguration("Packaging").ValidateDataAnnotations().ValidateOnStart();
        services.AddScoped<IPackagingFileValidator, PackagingFileValidator>();
        services.AddScoped<IStoredFileReader, StoredFileReader>();
        services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client(new AmazonS3Config { ForcePathStyle = true }));

        services.AddValidation();

        return services;
    }

    public static IEndpointRouteBuilder MapPackagingEndpoints(this IEndpointRouteBuilder app)
    {
        PackagingSubmissionEndpoints.Map(app);
        return app;
    }
}
