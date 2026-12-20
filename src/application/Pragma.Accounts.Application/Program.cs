using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Pragma.Accounts.Application;
using Pragma.Accounts.Infrastructure.Api;
//#if (bian)
using Pragma.Accounts.Infrastructure.Api.Bian; // profile:bian
//#endif
using Pragma.Accounts.Infrastructure.Helpers;
using Pragma.Accounts.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

// Secrets: Azure Key Vault is used only when KeyVault:Uri (KeyVault__Uri) is set; otherwise environment variables.
builder.Configuration.AddAccountsKeyVault();
builder.Logging.AddPragmaJsonFormatter(ServiceRegistration.ServiceName);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = ApiServiceCollectionExtensions.MaxRequestBodyBytes;
});

builder.Services
    .AddPragmaHelpers()
    .AddAccountsUseCases()
    .AddAccountsApi(builder.Configuration)
    .AddAccountsAdapters(builder.Configuration)
    .AddAccountsObservability(builder.Configuration);

var app = builder.Build();

// Local development only: production applies the versioned migrations with the EF Core migration bundle.
if (app.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Persistence:MigrateOnStartup"))
{
    await app.Services.MigratePersistenceAsync();
}

app.UsePragmaHelpers();
app.UseAccountsApi();

// Health checks are the only anonymous endpoints (besides the OpenAPI document when it is enabled).
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();
app.MapAccountEndpoints();
//#if (bian)
app.MapBianCurrentAccountEndpoints(); // profile:bian
//#endif

await app.RunAsync();
