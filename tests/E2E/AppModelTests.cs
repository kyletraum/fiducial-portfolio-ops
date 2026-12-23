using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;

namespace Portfolio.E2E;

/// <summary>
/// S-25b: "No test process ever mounts a named volume." Asserted on the app model the test
/// builder produces, before anything starts - so a regression fails here, not by quietly
/// writing test data into the developer's database.
/// </summary>
public class AppModelTests
{
    [Fact]
    public async Task The_test_builder_mounts_no_volume()
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(TestContext.Current.CancellationToken);

        var mounts = builder.Resources
            .SelectMany(r => r.Annotations.OfType<ContainerMountAnnotation>().Select(m => (r.Name, m)))
            .Where(x => x.m.Type == ContainerMountType.Volume)
            .Select(x => $"{x.Name}: {x.m.Source} -> {x.m.Target}")
            .ToList();

        Assert.Empty(mounts);
    }

    /// <summary>
    /// Slice 03 gate GT-W: the setup code is generated as 29 characters from the alphabet that leaves
    /// out i, l and o (about 131 bits), and it reaches the Api as configuration. Checked on the app
    /// model without starting it: resolving the parameter's VALUE waits for the app to start
    /// (EXECUTED: the first version of this test hung), so the test draws from the parameter's own
    /// generator and checks that the Api's environment names the parameter.
    /// </summary>
    [Fact]
    public async Task The_setup_code_is_generated_long_and_unambiguous()
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(TestContext.Current.CancellationToken);
        var parameter = builder.Resources.OfType<ParameterResource>().Single(p => p.Name == "setup-code");

        Assert.True(parameter.Secret);
        var generator = Assert.IsType<GenerateParameterDefault>(parameter.Default);
        Assert.Matches("^[a-hjkmnp-z]{29}$", generator.GetDefaultValue());

        var api = builder.Resources.Single(r => r.Name == "api");
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run));
        foreach (var callback in api.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        Assert.Same(parameter, context.EnvironmentVariables["Enrolment__SetupCode"]);
    }

    /// <summary>
    /// slice-05.md (SRC-10, R2-TST-12, TST-10): the app model runs the image the drill tests, pinned by
    /// digest, with the authentication the drill's servers copy. Seen failing with WithImageSHA256
    /// removed from the AppHost, and with the shared InitDbArgs edited.
    /// </summary>
    [Fact]
    public async Task Postgres_runs_the_pinned_image_with_the_drills_authentication()
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(TestContext.Current.CancellationToken);
        var postgres = builder.Resources.OfType<PostgresServerResource>().Single();

        var image = postgres.Annotations.OfType<ContainerImageAnnotation>().Single();
        Assert.Equal(Portfolio.AppHost.PostgresImage.Repository, image.Image);
        Assert.Null(image.Tag); // WithImageSHA256 replaces the tag: the digest is what runs, the tag is for the reader
        Assert.Equal(Portfolio.AppHost.PostgresImage.Sha256, image.SHA256);

        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Publish));
        foreach (var callback in postgres.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        Assert.Equal(Portfolio.AppHost.PostgresImage.HostAuthMethod, context.EnvironmentVariables["POSTGRES_HOST_AUTH_METHOD"]);
        Assert.Equal(Portfolio.AppHost.PostgresImage.InitDbArgs, context.EnvironmentVariables["POSTGRES_INITDB_ARGS"]);
    }

    /// <summary>
    /// Slice 04 step 1b (C4-5, SRC-6): the Api's connection uses its own login's parameter, and NO
    /// value in its environment reaches the postgres password, which WithReference(db) would hand
    /// it as the connection string and as separate variables. Read from the app model, so it runs
    /// in CI (step 6). Seen failing with WithReference(db) put back.
    /// </summary>
    [Fact]
    public async Task The_Api_connects_with_its_own_password_and_never_the_superusers()
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(TestContext.Current.CancellationToken);
        var postgres = builder.Resources.OfType<PostgresServerResource>().Single();
        var apiLogin = builder.Resources.OfType<ParameterResource>().Single(p => p.Name == "api-db-password");

        var api = builder.Resources.Single(r => r.Name == "api");
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Publish));
        foreach (var callback in api.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);

        var connection = Assert.IsType<ReferenceExpression>(context.EnvironmentVariables["ConnectionStrings__portfolio"]);
        Assert.Contains(apiLogin, Providers(connection));
        Assert.Contains("Username=portfolio_api", connection.Format);
        // Slice 04 step 3: the report runner's string, on the reporting login's own password.
        var reportingLogin = builder.Resources.OfType<ParameterResource>().Single(p => p.Name == "reporting-db-password");
        var reporting = Assert.IsType<ReferenceExpression>(context.EnvironmentVariables["ConnectionStrings__reporting"]);
        Assert.Contains(reportingLogin, Providers(reporting));
        Assert.DoesNotContain(apiLogin, Providers(reporting));
        Assert.Contains("Username=portfolio_reporting", reporting.Format);
        var reaching = context.EnvironmentVariables.Where(v => Providers(v.Value).Contains(postgres.PasswordParameter)).Select(v => v.Key).ToList();
        Assert.True(reaching.Count == 0, "the postgres password reaches the Api through: " + string.Join(", ", reaching));
    }

    /// <summary>Every value provider a value is built from, followed through nested expressions and connection strings.</summary>
    static IEnumerable<object> Providers(object? value) => value switch
    {
        ReferenceExpression e => e.ValueProviders.SelectMany(p => Providers(p).Prepend(p)),
        IResourceWithConnectionString r => Providers(r.ConnectionStringExpression).Prepend(r),
        ConnectionStringReference c => Providers(c.Resource),
        _ => [],
    };

    /// <summary>
    /// 2026-12-22 (Kyle): both instances are DEV, and the sign-in page says which. Under `aspire run`
    /// the label is "DEV (run)"; the published one is checked in BackupServicesTests.
    /// </summary>
    [Fact]
    public async Task The_api_is_labelled_as_the_run_instance()
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(TestContext.Current.CancellationToken);
        var api = builder.Resources.Single(r => r.Name == "api");
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run));
        foreach (var callback in api.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        Assert.Equal("DEV (run)", context.EnvironmentVariables["Portfolio__EnvironmentLabel"]);
    }
}
