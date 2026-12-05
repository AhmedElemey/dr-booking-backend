using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The upcoming caps count the account, family members included: three in one clinic and six across the platform. And a
// doctor or staff member booking as a patient is the same person, not a phone that is already in use.
public class BookingLimitTests(PostgresFixture db) : Phase2TestBase(db)
{
    [Fact]
    public async Task The_upcoming_cap_is_three_per_clinic_for_the_whole_account()
    {
        Enable(FeatureKeys.FamilyAccounts);
        var patient = await World.NewPatientAsync();
        for (var day = 2; day < 5; day++)
        {
            Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments", new { slotId = (await LocalSlotAsync(day, 9)).Id })).StatusCode);
        }

        // The fourth in the same clinic is refused, and a booking for a family member counts against the same three.
        var member = await World.WithDbAsync(async d =>
        {
            var child = new FamilyMember { OwnerUserId = patient.User!.Id, FullName = "Child", Relation = FamilyRelation.Child, CreatedAt = Now };
            d.FamilyMembers.Add(child);
            await d.SaveChangesAsync();
            return child;
        });
        var fourth = await patient.PostAsync("/api/v1/appointments", new { slotId = (await LocalSlotAsync(6, 9)).Id });
        var forMember = await patient.PostAsync("/api/v1/appointments", new { slotId = (await LocalSlotAsync(7, 9)).Id, familyMemberId = member.Id });

        Assert.Equal("BOOKING_LIMIT", fourth.Code);
        Assert.Equal("BOOKING_LIMIT", forMember.Code);

        // Another clinic is a different three, so the same account still books there.
        var otherDoctor = await World.NewDoctorAsync(await World.NewClinicAsync("Other Clinic"));
        Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments", new { slotId = (await World.NewSlotAsync(otherDoctor, TimeSpan.FromDays(3))).Id })).StatusCode);
    }

    [Fact]
    public async Task The_platform_cap_is_six_across_clinics_for_one_account()
    {
        var patient = await World.NewPatientAsync();
        var second = await World.NewDoctorAsync(await World.NewClinicAsync("Second Clinic"));
        foreach (var doctor in new[] { Doctor, second })
        {
            for (var day = 2; day < 5; day++)
            {
                var slot = await World.NewSlotAsync(doctor, TimeSpan.FromDays(day));
                Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id })).StatusCode);
            }
        }

        // Six is the ceiling: a seventh in a third clinic, which has its own free three, is still refused.
        var third = await World.NewDoctorAsync(await World.NewClinicAsync("Third Clinic"));
        var seventh = await patient.PostAsync("/api/v1/appointments", new { slotId = (await World.NewSlotAsync(third, TimeSpan.FromDays(2))).Id });

        Assert.Equal("BOOKING_LIMIT", seventh.Code);
    }

    [Fact]
    public async Task A_doctor_booking_as_a_patient_is_not_told_the_phone_is_in_use()
    {
        var phone = await World.WithDbAsync(d => d.Users.Where(u => u.Id == Doctor.UserId).Select(u => u.Phone).FirstAsync());

        var booked = await Staff.PostAsync("/api/v1/dashboard/appointments", new
        {
            slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id,
            patientPhone = phone,
            patientName = "Dr Test",
        });

        Assert.Equal(201, booked.StatusCode);
        var appointment = await AppointmentAsync(booked["id"].GetGuid());
        Assert.Equal(Doctor.UserId, appointment.PatientUserId);
    }
}
