using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace WasteSubmitRegPackagingApi.Test.ServiceTests.Platform;

/// <summary>
/// The app refuses to start with settings it can't run on, so a bad deployment fails at once instead of on the
/// first request. The rules for an ACL client are in AclOptionsValidatorTests; these show the checks run at startup.
/// </summary>
public class StartupValidationTest
{
    [Fact]
    public void The_app_does_not_start_with_a_half_configured_client()
    {
        var exception = StartupFailure(new()
        {
            ["Acl:Clients:HalfConfigured:Secret"] = "secret",
            ["Acl:Clients:HalfConfigured:Scopes:0"] = "read",
        });

        Assert.Contains("Acl:Clients:HalfConfigured:Type is required.", exception.Message);
    }

    [Fact]
    public void The_app_does_not_start_with_an_oauth_client_because_only_api_keys_are_supported()
    {
        var exception = StartupFailure(new()
        {
            ["Acl:Clients:OAuthClient:Type"] = "OAuth",
            ["Acl:Clients:OAuthClient:Secret"] = "secret",
            ["Acl:Clients:OAuthClient:Scopes:0"] = "read",
        });

        Assert.Contains(
            "Acl:Clients:OAuthClient:Type 'OAuth' is not supported. This service only accepts ApiKey clients.",
            exception.Message);
    }

    private static OptionsValidationException StartupFailure(Dictionary<string, string?> settings)
    {
        using var factory = new StartupFactory(settings);
        return Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
    }

    /// <summary>
    /// Starts the app so that a startup failure always reaches the test as the app's own exception.
    ///
    /// The app starts on its own thread, and when its startup fails it disposes its services. The test's thread has to
    /// be listening for the result before that, or it finds the services disposed and gets an
    /// <see cref="ObjectDisposedException"/> in place of the real failure. Which thread got there first was down to
    /// timing. So the app's start is held until the test is listening.
    /// </summary>
    private sealed class StartupFactory(Dictionary<string, string?> settings) : WebApplicationFactory<Program>
    {
        private readonly HeldAppStart _appStart = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            foreach (var (key, value) in settings)
                builder.UseSetting(key, value);
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureServices(services => services.AddSingleton<IHostLifetime>(_appStart));

            var host = builder.Build();
            var started = host.StartAsync();
            _appStart.Release();
            started.GetAwaiter().GetResult();
            return host;
        }
    }

    /// <summary>The host waits on its lifetime before it validates its settings, so this holds the app's start.</summary>
    private sealed class HeldAppStart : IHostLifetime
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _released.TrySetResult();

        public Task WaitForStartAsync(CancellationToken cancellationToken) => _released.Task.WaitAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
