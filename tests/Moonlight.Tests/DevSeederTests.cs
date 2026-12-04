using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

public class DevSeederTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task The_second_clinic_is_opt_in_and_has_its_own_people()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var config = scope.ServiceProvider.GetRequiredService<ClinicConfig>();
        var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();

        await DevSeeder.SeedAsync(context, config, clock, NullLogger.Instance);
        Assert.False(await context.Clinics.AnyAsync(c => c.NameEn == "Bright Smile Clinic"));

        await DevSeeder.SeedAsync(context, config, clock, NullLogger.Instance, default, secondClinic: true);
        await DevSeeder.SeedAsync(context, config, clock, NullLogger.Instance, default, secondClinic: true);

        var first = await context.Clinics.SingleAsync(c => c.NameEn == "Smile Care Clinic");
        var second = await context.Clinics.SingleAsync(c => c.NameEn == "Bright Smile Clinic");
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(1, await context.Doctors.CountAsync(d => d.ClinicId == second.Id));
        Assert.Equal(3, await context.Doctors.CountAsync(d => d.ClinicId == first.Id));
        Assert.Equal(2, await context.ClinicStaff.CountAsync(s => s.ClinicId == second.Id));
        Assert.Equal(1, await context.ClinicStaff.CountAsync(s => s.ClinicId == second.Id && s.IsAdmin));
        Assert.Equal(0, await context.ClinicStaff.CountAsync(s => s.ClinicId == first.Id && s.IsAdmin));
        Assert.True(await context.Slots.AnyAsync(s => s.Doctor!.ClinicId == second.Id));
    }
}
