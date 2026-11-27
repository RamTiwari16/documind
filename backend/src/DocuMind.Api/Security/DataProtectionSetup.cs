using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.Security;

/// <summary>
/// Where the ASP.NET data-protection key ring is kept (ADR-022). Empty (the default) leaves the framework default: a folder under the
/// user profile, which inside a container is lost when the container is recreated. In Docker compose it is a named volume.
/// The keys are plain XML in that folder: whoever can read it can unprotect what the ring protected, so keep it out of the repo, out of
/// an image layer and away from other containers; owner-only permissions (0700) on the folder are the control (the Dockerfile sets them).
/// </summary>
public sealed class DataProtectionKeysOptions
{
    public const string SectionName = "DataProtection";

    /// <summary>An absolute folder. Empty = the framework default.</summary>
    public string KeysPath { get; set; } = string.Empty;
}

public sealed class DataProtectionKeysOptionsValidator : IValidateOptions<DataProtectionKeysOptions>
{
    public ValidateOptionsResult Validate(string? name, DataProtectionKeysOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.KeysPath))
        {
            return ValidateOptionsResult.Success;
        }

        if (options.KeysPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathFullyQualified(options.KeysPath))
        {
            return ValidateOptionsResult.Fail("DataProtection:KeysPath must be an absolute folder path (or empty for the framework default).");
        }

        return ValidateOptionsResult.Success;
    }
}

internal static class DataProtectionSetup
{
    public static IServiceCollection AddKeyRingPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<DataProtectionKeysOptions>, DataProtectionKeysOptionsValidator>();
        services.AddOptions<DataProtectionKeysOptions>().Bind(configuration.GetSection(DataProtectionKeysOptions.SectionName)).ValidateOnStart();

        // AddAuthentication already adds data protection; this makes it explicit and adds the key-ring location. The setting is read when
        // the key ring is first used (not while services are registered), so a test host's settings are honoured, as for the other options.
        services.AddDataProtection();
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>, ConfigureKeyRing>();
        return services;
    }

    // The same thing PersistKeysToFileSystem(DirectoryInfo) does, but deferred until the options are read.
    private sealed class ConfigureKeyRing(IOptions<DataProtectionKeysOptions> keys, ILoggerFactory loggerFactory) : IConfigureOptions<KeyManagementOptions>
    {
        public void Configure(KeyManagementOptions options)
        {
            var path = keys.Value.KeysPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                options.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(path), loggerFactory);
            }
        }
    }
}
