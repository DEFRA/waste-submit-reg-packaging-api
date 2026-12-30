using Amazon.Runtime;
using Amazon.S3;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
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
        services.AddHostedService<PackagingFileValidationWorker>();
        services.AddValidation();

        // Reading packaging files from S3, to validate and download them, and writing the rows of submitted ones in the background.
        services.TryAddSingleton(CreateS3Client);
        services.AddScoped<IPackagingFileStore, S3PackagingFileStore>();
        services.AddScoped<IPackagingDataRowWriter, PackagingDataRowWriter>();
        services.AddHostedService<PackagingDataExtractionWorker>();

        // Only used by the test-only endpoint that deletes a test organisation's submissions.
        services.AddSingleton(CdpEnvironment.Current());
        services.AddOptions<PackagingTestDataOptions>().BindConfiguration("PackagingTestData");
        services.AddHttpClient<IOrganisationLookup, WasteOrganisationsLookup>(client => client.Timeout = TimeSpan.FromSeconds(10));

        return services;
    }

    /// <summary>
    /// In CDP the client takes its region and credentials from the service's environment. Locally
    /// <c>Packaging:S3ServiceUrl</c> points it at the S3 emulator, which takes any credentials.
    /// </summary>
    private static IAmazonS3 CreateS3Client(IServiceProvider services)
    {
        var serviceUrl = services.GetRequiredService<IOptions<PackagingOptions>>().Value.S3ServiceUrl;
        if (string.IsNullOrWhiteSpace(serviceUrl))
            return new AmazonS3Client();

        return new AmazonS3Client(
            new BasicAWSCredentials("test", "test"),
            new AmazonS3Config { ServiceURL = serviceUrl, ForcePathStyle = true, AuthenticationRegion = "eu-west-2" });
    }

    public static IEndpointRouteBuilder MapPackagingEndpoints(this IEndpointRouteBuilder app)
    {
        PackagingSubmissionEndpoints.Map(app);
        PackagingTestDataEndpoints.Map(app);
        return app;
    }
}
