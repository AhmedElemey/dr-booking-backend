using Moonlight.Api.Common;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

public sealed class FeatureServiceTests
{
    private static readonly ClinicConfig Config = ClinicConfigLoader.LoadFile(Path.Combine(AppContext.BaseDirectory, "clinic.config.json"));

    private static FeatureService NewService() => new(Config, TimeProvider.System);

    [Fact]
    public void Starts_with_the_clinic_config_defaults()
    {
        var service = NewService();

        Assert.Equal(FeatureSources.Defaults, service.Current.Source);
        Assert.Equal(FeatureKeys.All.Count, service.Current.Features.Count);
        Assert.True(service.IsEnabled(FeatureKeys.GuestBrowsing));
        Assert.False(service.IsEnabled(FeatureKeys.SmsNotifications));
    }

    [Fact]
    public void Apply_ignores_unknown_keys_and_falls_back_for_missing_ones()
    {
        var service = NewService();
        var at = new DateTime(2026, 11, 14, 17, 0, 0, DateTimeKind.Utc);

        service.Apply(new Dictionary<string, bool> { [FeatureKeys.MultiBranch] = false, ["telepathy"] = true }, FeatureSources.Console, at);

        Assert.False(service.IsEnabled(FeatureKeys.MultiBranch));
        Assert.True(service.IsEnabled(FeatureKeys.PatientSelfService));
        Assert.False(service.Current.Features.ContainsKey("telepathy"));
        Assert.Equal(FeatureSources.Console, service.Current.Source);
        Assert.Equal(at, service.Current.UpdatedAt);
    }

    [Fact]
    public void Require_throws_a_feature_disabled_problem_naming_the_feature()
    {
        var service = NewService();
        service.Require(FeatureKeys.PatientSelfService);

        service.Apply(new Dictionary<string, bool> { [FeatureKeys.PatientSelfService] = false }, FeatureSources.Console, DateTime.UtcNow);
        var ex = Assert.Throws<ApiException>(() => service.Require(FeatureKeys.PatientSelfService));

        Assert.Equal("FEATURE_DISABLED", ex.Code);
        Assert.Equal(FeatureKeys.PatientSelfService, ex.Extensions!["feature"]);
        Assert.Equal(403, ErrorCodes.StatusOf(ex.Code));
    }

    [Fact]
    public void The_problem_title_is_localized()
    {
        Assert.Equal("Feature unavailable", ErrorCodes.TitleOf(ErrorCodes.FeatureDisabled, "en"));
        Assert.Equal("الخدمة غير متاحة", ErrorCodes.TitleOf(ErrorCodes.FeatureDisabled, "ar"));
    }
}
