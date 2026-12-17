using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// A doctor may hide his own prices, and the clinic admin may set the switch for any doctor of the clinic. Reception may
// not touch it, and a doctor may not touch another doctor's. Hiding them takes the fee and the services' prices out of
// the public API; booking is unchanged, and the clinic's own switch or the platform's still wins over the doctor's.
public class DoctorPriceSwitchTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Route = "/api/v1/dashboard/doctors";

    private Task SetFeeAsync(Guid doctorId, decimal fee) =>
        World.WithDbAsync(async d =>
        {
            var row = await d.Doctors.FirstAsync(x => x.Id == doctorId);
            row.ConsultationFeeEgp = fee;
            await d.SaveChangesAsync();
            return 0;
        });

    // The body a client sends: everything the clinic set, sent back unchanged, plus the switch.
    private static object Body(Doctor doctor, decimal fee, bool? showPrices) => new
    {
        nameAr = doctor.NameAr,
        nameEn = doctor.NameEn,
        specialtyId = ReferenceData.GeneralDentistryId,
        consultationFeeEgp = fee,
        showPrices,
    };

    private Task<bool> ShowPricesAsync(Guid doctorId) =>
        World.WithDbAsync(d => d.Doctors.AsNoTracking().Where(x => x.Id == doctorId).Select(x => x.ShowPrices).FirstAsync());

    [Fact]
    public async Task A_doctor_hides_his_own_prices_and_the_public_api_stops_answering_them()
    {
        await SetFeeAsync(Doctor.Id, 250);
        var profile = await World.Anonymous().GetAsync($"/api/v1/doctors/{Doctor.Id}", "en");
        Assert.Equal(250m, profile["consultationFeeEgp"].GetDecimal());
        Assert.Equal(300m, profile["services"][0].GetProperty("priceEgp").GetDecimal());

        var hidden = await DoctorSession.PutAsync($"{Route}/{Doctor.Id}", Body(Doctor, 250, false));
        Assert.Equal(200, hidden.StatusCode);
        Assert.False(await ShowPricesAsync(Doctor.Id));

        var after = await World.Anonymous().GetAsync($"/api/v1/doctors/{Doctor.Id}", "en");
        Assert.Equal(JsonValueKind.Null, after["consultationFeeEgp"].ValueKind);
        Assert.All(after["services"].EnumerateArray(), s => Assert.Equal(JsonValueKind.Null, s.GetProperty("priceEgp").ValueKind));

        // The list the patient browses says nothing either.
        var list = await World.Anonymous().GetAsync("/api/v1/doctors?pageSize=50", "en");
        var row = list.Body.GetProperty("items").EnumerateArray().First(d => d.GetProperty("id").GetGuid() == Doctor.Id);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("consultationFeeEgp").ValueKind);

        // Booking works exactly as before: the price is the clinic's business, not the patient's until he is there.
        var patient = await World.NewPatientAsync();
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(1))).Id });
        Assert.Equal(201, booked.StatusCode);
    }

    [Fact]
    public async Task The_coupon_check_names_no_amount_while_the_prices_are_hidden()
    {
        Enable(FeatureKeys.Promotions);
        await SetFeeAsync(Doctor.Id, 250);
        await NewCouponAsync("HIDDEN10");
        var patient = await World.NewPatientAsync();

        // With his prices showing, the check says what the code takes off and what is left to pay.
        var shown = await patient.PostAsync("/api/v1/coupons/validate", new { code = "HIDDEN10", doctorId = Doctor.Id, serviceId = Service.Id });
        Assert.Equal(200, shown.StatusCode);
        Assert.True(shown["valid"].GetBoolean());
        Assert.Equal(30m, shown["discountEgp"].GetDecimal());
        Assert.Equal(270m, shown["totalEgp"].GetDecimal());

        // Hiding them takes both numbers out: a discount is the price in another shape, so the check says the code works
        // and nothing about what it is worth.
        var hidden = await DoctorSession.PutAsync($"{Route}/{Doctor.Id}", Body(Doctor, 250, false));
        Assert.Equal(200, hidden.StatusCode);

        var check = await patient.PostAsync("/api/v1/coupons/validate", new { code = "HIDDEN10", doctorId = Doctor.Id, serviceId = Service.Id });
        Assert.Equal(200, check.StatusCode);
        Assert.True(check["valid"].GetBoolean());
        Assert.Equal(JsonValueKind.Null, check["discountEgp"].ValueKind);
        Assert.Equal(JsonValueKind.Null, check["totalEgp"].ValueKind);
    }

    [Fact]
    public async Task A_patient_appointment_answers_no_amount_while_the_prices_are_hidden()
    {
        await SetFeeAsync(Doctor.Id, 250);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromDays(1));

        // While his prices show, the booking answer carries them.
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, serviceId = Service.Id });
        Assert.Equal(201, booked.StatusCode);
        Assert.Equal(300m, booked["priceEgp"].GetDecimal());
        Assert.Equal(300m, booked["totalEgp"].GetDecimal());
        Assert.Equal(300m, booked["service"].GetProperty("priceEgp").GetDecimal());

        var hidden = await DoctorSession.PutAsync($"{Route}/{Doctor.Id}", Body(Doctor, 250, false));
        Assert.Equal(200, hidden.StatusCode);

        // The three patient reads answer no amount: the details of that visit, the list it appears in, and the answer
        // to a new booking.
        AssertNoAmounts((await patient.GetAsync($"/api/v1/appointments/{booked.Id}")).Body);

        var list = await patient.GetAsync("/api/v1/appointments");
        Assert.Equal(200, list.StatusCode);
        var row = list.Body.GetProperty("items").EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == booked.Id);
        AssertNoAmounts(row);

        var second = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id, serviceId = Service.Id });
        Assert.Equal(201, second.StatusCode);
        AssertNoAmounts(second.Body);

        // The status does not bring it back: once the visit is over, the patient's own reads still name no amount.
        Factory.Clock.Advance(slot.StartsAt.AddHours(1) - Now);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked.Id)}/complete")).StatusCode);
        var past = await patient.GetAsync($"/api/v1/appointments/{booked.Id}");
        Assert.Equal(200, past.StatusCode);
        Assert.Equal("Completed", past["status"].GetString());
        AssertNoAmounts(past.Body);

        // The clinic still sees what it charges: the desk collects it.
        var desk = await ClinicAdmin.GetAsync($"/api/v1/dashboard/appointments/{booked.Id}");
        Assert.Equal(200, desk.StatusCode);
        Assert.Equal(300m, desk["priceEgp"].GetDecimal());
        Assert.Equal(300m, desk["totalEgp"].GetDecimal());
    }

    private static void AssertNoAmounts(System.Text.Json.JsonElement appointment)
    {
        Assert.Equal(JsonValueKind.Null, appointment.GetProperty("priceEgp").ValueKind);
        Assert.Equal(JsonValueKind.Null, appointment.GetProperty("discountEgp").ValueKind);
        Assert.Equal(JsonValueKind.Null, appointment.GetProperty("totalEgp").ValueKind);
        Assert.Equal(JsonValueKind.Null, appointment.GetProperty("service").GetProperty("priceEgp").ValueKind);
    }

    [Fact]
    public async Task The_clinic_admin_sets_the_switch_for_any_doctor_and_reception_cannot_touch_it()
    {
        await SetFeeAsync(Doctor.Id, 250);
        var other = await World.NewDoctorAsync(Clinic, "Dr Second");

        Assert.Equal(200, (await ClinicAdmin.PutAsync($"{Route}/{other.Id}", Body(other, 0, false))).StatusCode);
        Assert.False(await ShowPricesAsync(other.Id));

        var refused = await Staff.PutAsync($"{Route}/{Doctor.Id}", Body(Doctor, 250, false));
        Assert.Equal(403, refused.StatusCode);
        Assert.True(await ShowPricesAsync(Doctor.Id));
    }

    [Fact]
    public async Task A_doctor_cannot_touch_another_doctors_switch_and_another_clinic_cannot_either()
    {
        var other = await World.NewDoctorAsync(Clinic, "Dr Second");
        Assert.Equal(404, (await DoctorSession.PutAsync($"{Route}/{other.Id}", Body(other, 0, false))).StatusCode);
        Assert.True(await ShowPricesAsync(other.Id));

        var elsewhere = await World.NewClinicAsync("Elsewhere");
        var stranger = await World.NewDoctorAsync(elsewhere, "Dr Elsewhere");
        Assert.Equal(404, (await ClinicAdmin.PutAsync($"{Route}/{stranger.Id}", Body(stranger, 0, false))).StatusCode);
        Assert.True(await ShowPricesAsync(stranger.Id));
    }

    [Fact]
    public async Task A_clinic_that_hides_its_prices_wins_over_the_doctors_own_switch()
    {
        await SetFeeAsync(Doctor.Id, 250);
        Assert.True(await ShowPricesAsync(Doctor.Id));

        await World.WithDbAsync(async d =>
        {
            (await d.Clinics.FirstAsync(c => c.Id == Clinic.Id)).ShowPrices = false;
            await d.SaveChangesAsync();
            return 0;
        });

        var profile = await World.Anonymous().GetAsync($"/api/v1/doctors/{Doctor.Id}", "en");
        Assert.Equal(JsonValueKind.Null, profile["consultationFeeEgp"].ValueKind);
        Assert.All(profile["services"].EnumerateArray(), s => Assert.Equal(JsonValueKind.Null, s.GetProperty("priceEgp").ValueKind));
    }
}
