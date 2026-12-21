using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Azure.Identity;

namespace Pragma.Accounts.Application;

/// <summary>
/// Azure Key Vault as a configuration source. It is active only when KeyVault:Uri (environment variable
/// KeyVault__Uri) is set, so local development keeps using environment variables and user secrets.
/// Secret names use "--" instead of ":" (for example ConnectionStrings--Accounts).
/// </summary>
public static class KeyVaultConfiguration
{
    public const string UriKey = "KeyVault:Uri";

    /// <summary>How often secrets are re-read, so a rotated secret is picked up without a restart.</summary>
    public static readonly TimeSpan ReloadInterval = TimeSpan.FromMinutes(30);

    /// <summary>Returns the vault URI when configured; throws when it is set but not a valid absolute https URI.</summary>
    public static Uri? GetVaultUri(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var value = configuration[UriKey];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri
            : throw new InvalidOperationException($"{UriKey} must be an absolute https URI");
    }

    /// <summary>Adds Key Vault (DefaultAzureCredential: managed identity in Azure, developer login locally) when configured.</summary>
    public static IConfigurationBuilder AddAccountsKeyVault(this ConfigurationManager configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var vault = GetVaultUri(configuration);
        if (vault is not null)
        {
            configuration.AddAzureKeyVault(vault, new DefaultAzureCredential(), new AzureKeyVaultConfigurationOptions { ReloadInterval = ReloadInterval });
        }

        return configuration;
    }
}
