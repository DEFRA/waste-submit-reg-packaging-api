using System.Runtime.ExceptionServices;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Testcontainers.PostgreSql;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.SharedKernel.Infrastructure.Http;
using WasteSubmitRegPackaging.SharedKernel.Users;

namespace WasteSubmitRegPackagingApi.Test.Support;

/// <summary>
/// The service under test, started once and shared by every service test in the run (an assembly fixture: see
/// <c>AssemblyFixtures.cs</c>). It owns a throwaway Postgres with the real Liquibase changelog applied, and the host
/// (<see cref="App"/>), started on first use so that database tests never boot one. Tests share the data too, so each
/// one uses its own organisations and reference numbers. Test classes reach it through <see cref="ServiceTestBase"/>.
/// <para>
/// The shared host's test client has the read and write scopes, a second client has only read
/// (<c>readOnly: true</c>), and S3 is a <see cref="FakePackagingFileStore"/> whose files pass validation. A test that
/// needs another clock, file store, upstream or setting builds its own <see cref="AclTestFactory"/> instead.
/// </para>
/// It needs Docker; without it, <see cref="SkipReason"/> is set and the tests skip, as in the Dockerfile build. In CI
/// the tests fail instead (<see cref="TestEnvironment.DockerIsRequired"/>). A failure to start is kept and thrown only
/// to the tests that use the database, so it doesn't fail the whole run.
/// </summary>
public sealed class ServiceFixture : IAsyncLifetime
{
    private const string LiquibaseImage = "liquibase/liquibase:5.0.1";

    private INetwork? _network;
    private PostgreSqlContainer? _postgres;
    private ExceptionDispatchInfo? _startFailure;
    private readonly Lazy<(AclTestFactory Factory, WebApplicationFactory<Program> App)> _host;

    public ServiceFixture() => _host = new(StartHost);

    public string? SkipReason { get; private set; }

    /// <summary>Where the database is, for a test that starts a host of its own against it.</summary>
    public NpgsqlConnectionStringBuilder ConnectionDetails => new(Postgres.GetConnectionString());

    /// <summary>The host every service test shares, started on first use. Never dispose it in a test.</summary>
    public WebApplicationFactory<Program> App => _host.Value.App;

    public HttpClient Client(ProducerUser producer, bool readOnly = false) => Client(App, producer, readOnly);

    public HttpClient Client(RegulatorUser regulator, bool readOnly = false) => Client(App, regulator, readOnly);

    public HttpClient Client(IReadOnlyDictionary<string, string>? userHeaders = null, bool readOnly = false) =>
        Client(App, userHeaders, readOnly);

    /// <summary>A client of <paramref name="app"/>, acting as <paramref name="producer"/>.</summary>
    public static HttpClient Client(WebApplicationFactory<Program> app, ProducerUser producer, bool readOnly = false) =>
        Client(app, new Dictionary<string, string>
        {
            [UserHeaders.UserId] = producer.UserId.ToString(),
            [UserHeaders.Type] = "Producer",
            [UserHeaders.OrganisationId] = producer.OrganisationId.ToString()
        }, readOnly);

    /// <summary>A client of <paramref name="app"/>, acting as <paramref name="regulator"/>.</summary>
    public static HttpClient Client(WebApplicationFactory<Program> app, RegulatorUser regulator, bool readOnly = false) =>
        Client(app, new Dictionary<string, string>
        {
            [UserHeaders.UserId] = regulator.UserId.ToString(),
            [UserHeaders.Type] = "Regulator"
        }, readOnly);

    /// <summary>
    /// A client of <paramref name="app"/> with these user headers. <paramref name="readOnly"/> signs in as the client
    /// with only the read scope.
    /// </summary>
    public static HttpClient Client(
        WebApplicationFactory<Program> app, IReadOnlyDictionary<string, string>? userHeaders = null, bool readOnly = false)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = readOnly
            ? AclTestFactory.Basic(AclTestFactory.ReadOnlyClientId, AclTestFactory.Secret)
            : AclTestFactory.Basic(AclTestFactory.ClientId, AclTestFactory.Secret);

        foreach (var (name, value) in userHeaders ?? new Dictionary<string, string>())
            client.DefaultRequestHeaders.Add(name, value);

        return client;
    }

    public DbContextOptions<TContext> Options<TContext>(Action<DbContextOptionsBuilder<TContext>>? configure = null)
        where TContext : DbContext
    {
        var builder = new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(Postgres.GetConnectionString())
            .UseSnakeCaseNamingConvention();
        configure?.Invoke(builder);
        return builder.Options;
    }

    public async ValueTask InitializeAsync()
    {
        try
        {
            _network = new NetworkBuilder().Build();
            await _network.CreateAsync();

            _postgres = new PostgreSqlBuilder("postgres:16-alpine")
                .WithNetwork(_network)
                .WithNetworkAliases("postgres")
                .Build();
            await _postgres.StartAsync();

            await ApplyChangelogAsync();
        }
        catch (DockerUnavailableException) when (!TestEnvironment.DockerIsRequired)
        {
            SkipReason = "Docker is not available, so there is no Postgres to apply the changelog to.";
        }
        catch (Exception exception)
        {
            _startFailure = ExceptionDispatchInfo.Capture(exception);
        }
    }

    private (AclTestFactory, WebApplicationFactory<Program>) StartHost()
    {
        var settings = new Dictionary<string, string?>(PostgresSettings.For(ConnectionDetails))
        {
            [$"Acl:Clients:{AclTestFactory.ClientId}:Scopes:1"] = "write"
        };

        var factory = new AclTestFactory(settings);
        var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Scoped<IPackagingFileStore>(_ => new FakePackagingFileStore()))));

        // Start it now, once, rather than on whichever parallel test asks first.
        _ = app.Services;
        return (factory, app);
    }

    private PostgreSqlContainer Postgres
    {
        get
        {
            _startFailure?.Throw();
            return _postgres!;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_host.IsValueCreated)
        {
            await _host.Value.App.DisposeAsync();
            await _host.Value.Factory.DisposeAsync();
        }
        if (_postgres is not null)
            await _postgres.DisposeAsync();
        if (_network is not null)
            await _network.DisposeAsync();
    }

    private async Task ApplyChangelogAsync()
    {
        var connection = new NpgsqlConnectionStringBuilder(_postgres!.GetConnectionString());
        var changelog = Path.Combine(AppContext.BaseDirectory, "changelog");

        await using var liquibase = new ContainerBuilder(LiquibaseImage)
            .WithNetwork(_network)
            .WithResourceMapping(new DirectoryInfo(changelog), "/liquibase/changelog/")
            .WithEntrypoint("/bin/sh", "-c")
            .WithCommand(
                "liquibase lpm add postgresql --global && " +
                "liquibase --search-path=/liquibase/changelog --changelog-file=db.changelog.xml " +
                $"--url=jdbc:postgresql://postgres:5432/{connection.Database} " +
                $"--username={connection.Username} --password={connection.Password} update")
            .Build();

        await liquibase.StartAsync();
        var exitCode = await liquibase.GetExitCodeAsync();
        if (exitCode != 0)
        {
            var (stdout, stderr) = await liquibase.GetLogsAsync();
            throw new InvalidOperationException($"Liquibase update failed ({exitCode}).\n{stdout}\n{stderr}");
        }
    }
}
