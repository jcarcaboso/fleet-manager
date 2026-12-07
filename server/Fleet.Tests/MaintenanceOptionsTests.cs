using Fleet.Server.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Fleet.Tests;

/// <summary>How the <c>Maintenance</c> configuration section becomes the retention policy.</summary>
public sealed class MaintenanceOptionsTests
{
    [Theory]
    [InlineData(null, 90)]
    [InlineData("30", 30)]
    [InlineData("", null)]
    public void History_retention_defaults_to_90_days_and_an_empty_value_turns_it_off(string? configured, int? days)
    {
        var values = new Dictionary<string, string?> { ["Maintenance:AuditRetentionDays"] = "" };
        if (configured is not null) values["Maintenance:HistoryRetentionDays"] = configured;
        using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build())
            .AddOptions<MaintenanceOptions>().BindConfiguration("Maintenance").ValidateDataAnnotations().Services
            .BuildServiceProvider();

        var options = services.GetRequiredService<IOptions<MaintenanceOptions>>().Value;

        Assert.Equal(days, options.HistoryRetentionDays);
        var policy = options.Policy();
        Assert.Equal(days is int d ? TimeSpan.FromDays(d) : null, policy.HistoryRetention);
        Assert.Null(policy.AuditEventRetention);
        Assert.Equal(100, policy.RetainedRevisions);
    }
}
