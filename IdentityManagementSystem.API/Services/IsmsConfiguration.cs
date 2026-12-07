namespace IdentityManagementSystem.API.Services;

/// <summary>تنظیمات اینترانت را با قرارداد پیکربندی کتابخانهٔ امنیتی تطبیق می‌دهد.</summary>
public sealed class IsmsConfiguration(Microsoft.Extensions.Configuration.IConfiguration configuration)
    : ISMSControlsValidator.Configuration.IConfiguration
{
    public ISMSControlsValidator.Configuration.IConfigurationSection GetSection(string key)
        => new Section(configuration.GetRequiredSection(key));

    public T GetValue<T>(string key, T defaultValue = default!)
    {
        var section = configuration.GetSection(key.Replace('.', ':'));
        return section.Exists() ? section.Get<T>()! : defaultValue;
    }

    private sealed class Section(Microsoft.Extensions.Configuration.IConfigurationSection configuration)
        : ISMSControlsValidator.Configuration.IConfigurationSection
    {
        public T GetValue<T>(string key, T defaultValue = default!)
        {
            var section = configuration.GetSection(key);
            return section.Exists() ? section.Get<T>()! : defaultValue;
        }

        public T Get<T>() where T : new() => configuration.Get<T>() ?? new T();
    }
}
