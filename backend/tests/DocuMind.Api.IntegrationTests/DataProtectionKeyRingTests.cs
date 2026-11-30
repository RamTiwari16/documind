using DocuMind.Api.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// ASP.NET's data-protection key ring is kept in a configurable folder (DataProtection:KeysPath, ADR-022), so that it survives the
/// API container being recreated. Nothing in the app protects data with it today (see the ADR); the folder is persisted anyway.
/// </summary>
public class DataProtectionKeyRingTests
{
    private static readonly DataProtectionKeysOptionsValidator Validator = new();

    [Fact]
    public void No_key_folder_is_fine_and_leaves_the_framework_default()
    {
        Validator.Validate(null, new DataProtectionKeysOptions()).Succeeded.ShouldBeTrue();
        Validator.Validate(null, new DataProtectionKeysOptions { KeysPath = "   " }).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void An_absolute_key_folder_is_accepted()
    {
        var path = Path.Combine(Path.GetTempPath(), "documind-keys");

        Validator.Validate(null, new DataProtectionKeysOptions { KeysPath = path }).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("keys")]
    [InlineData("./keys")]
    [InlineData("..\\keys")]
    public void A_relative_key_folder_is_refused_because_it_would_depend_on_the_working_directory(string path)
    {
        var result = Validator.Validate(null, new DataProtectionKeysOptions { KeysPath = path });

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("DataProtection:KeysPath");
    }

    [Fact]
    public void The_configured_folder_becomes_the_key_ring_and_the_keys_land_in_it()
    {
        var keys = Path.Combine(Path.GetTempPath(), "documind-keys-" + Guid.NewGuid().ToString("N"));
        using var factory = new SettingsOverrideFactory(new Dictionary<string, string?> { ["DataProtection:KeysPath"] = keys });
        try
        {
            var repository = factory.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository;

            repository.ShouldBeOfType<FileSystemXmlRepository>().Directory.FullName.ShouldBe(Path.GetFullPath(keys));

            // The ring really writes there (a key is created the first time something is protected).
            var protectedValue = factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("value");
            protectedValue.ShouldNotBeNullOrEmpty();
            Directory.GetFiles(keys, "key-*.xml").ShouldNotBeEmpty();
        }
        finally
        {
            if (Directory.Exists(keys))
            {
                Directory.Delete(keys, recursive: true);
            }
        }
    }

    [Fact]
    public void A_key_made_before_a_restart_still_unprotects_after_it_because_the_ring_is_on_disk()
    {
        var keys = Path.Combine(Path.GetTempPath(), "documind-keys-" + Guid.NewGuid().ToString("N"));
        var settings = new Dictionary<string, string?> { ["DataProtection:KeysPath"] = keys };
        try
        {
            string protectedValue;
            using (var first = new SettingsOverrideFactory(settings))
            {
                protectedValue = first.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("survives");
            }

            // A new host (a "recreated container") reading the same folder.
            using var second = new SettingsOverrideFactory(settings);
            second.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(protectedValue).ShouldBe("survives");
        }
        finally
        {
            if (Directory.Exists(keys))
            {
                Directory.Delete(keys, recursive: true);
            }
        }
    }

    [Fact]
    public void Without_a_key_folder_setting_the_option_stays_empty_and_the_framework_default_applies()
    {
        using var factory = new SettingsOverrideFactory(new Dictionary<string, string?>());

        factory.Services.GetRequiredService<IOptions<DataProtectionKeysOptions>>().Value.KeysPath.ShouldBeEmpty();
    }
}
